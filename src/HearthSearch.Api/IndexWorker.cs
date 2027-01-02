using HearthSearch.Core.Configuration;
using HearthSearch.Indexing.Lucene;
using HearthSearch.Infrastructure.Persistence;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HearthSearch.Api;

public sealed record IndexStatus(long Generation, long Checkpoint, long Pending, long Stale, long Failures,
    string Active = "original", bool Rebuilding = false, long Scanned = 0)
{
    public string Schema => IndexSchema.Version;
    public string Analyzer => IndexSchema.AnalyzerVersion;
}

public sealed class IndexWorker(IndexOutbox outbox, LuceneSearcherSource source, IOptions<IndexingOptions> configuration,
    TimeProvider clock, ILogger<IndexWorker> logger, OperatorMonitor? monitor = null) : BackgroundService, IAsyncDisposable
{
    private LuceneIndex Index => source.Current;
    private volatile IndexStatus status = new(0, 0, 0, 0, 0);
    public IndexStatus Status => status;
    private int refreshRequested;

    // Changes applied to the index writer but not yet durable. They stay pending in the database
    // until a commit succeeds, so an interruption only repeats them.
    private readonly List<long> applied = [];
    private long appliedStale;
    private long pending;

    public void RequestRefresh() => Interlocked.Exchange(ref refreshRequested, 1);

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None);
        Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        var options = configuration.Value;
        var refresh = clock.GetUtcNow() + options.RefreshInterval;
        var commit = clock.GetUtcNow() + options.CommitInterval;
        long after = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    bool more = false;
                    if (applied.Count == 0)
                    {
                        // A transaction can commit a lower sequence after a higher one was read, so
                        // every cycle starts again from the oldest pending change.
                        after = 0;
                        if (File.Exists(source.RequestPath))
                            await RebuildAsync(token);
                    }
                    if (applied.Count < options.MaximumUncommittedChanges)
                    {
                        var batch = await outbox.ReadAsync(token, after);
                        if (after == 0)
                        {
                            pending = batch.Pending;
                            status = status with { Checkpoint = batch.Checkpoint };
                        }
                        Apply(Index, batch, token);
                        Track(batch);
                        if (batch.Changes.Count > 0)
                            after = batch.Changes[^1].Sequence;
                        more = batch.More;
                        status = status with { Pending = pending, Generation = Index.Generation, Active = source.Name };
                    }
                    var now = clock.GetUtcNow();
                    if (Interlocked.Exchange(ref refreshRequested, 0) != 0 || now >= refresh)
                    {
                        Index.Refresh(token);
                        refresh = now + options.RefreshInterval;
                    }
                    if (now >= commit || applied.Count >= options.MaximumUncommittedChanges)
                    {
                        await CommitAsync(token);
                        commit = now + options.CommitInterval;
                    }
                    if (!more)
                        await Task.Delay(100, token);
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    status = status with { Failures = status.Failures + 1 };
                    logger.LogError(error, "Index processing failed at checkpoint {Checkpoint}", status.Checkpoint);
                    await Task.Delay(1000, token);
                }
            }
        }
        finally
        {
            await CommitAsync(CancellationToken.None);
        }
    }

    private async Task RebuildAsync(CancellationToken token)
    {
        status = status with { Rebuilding = true, Scanned = 0, Active = source.Name };
        logger.LogInformation("Rebuilding index from generation {Generation}", source.Name);
        try
        {
            await source.ReplaceAsync(async candidate =>
            {
                var last = await outbox.LastIdAsync(token);
                var cursor = "";
                while (true)
                {
                    var documents = await outbox.ScanAsync(cursor, last, token);
                    if (documents.Count == 0)
                        break;
                    foreach (var document in documents)
                        candidate.Upsert(document, token);
                    cursor = documents[^1].Id;
                    status = status with { Scanned = status.Scanned + documents.Count };
                }

                // This worker alone acknowledges changes. Leave replay pending until activation succeeds.
                long through = await outbox.WatermarkAsync(token);
                long after = 0;
                while (after < through)
                {
                    var replay = await outbox.ReadAsync(token, after, through);
                    if (replay.Changes.Count == 0)
                        break;
                    Apply(candidate, replay, token);
                    if (after == 0)
                        pending = replay.Pending;
                    Track(replay);
                    after = replay.Changes[^1].Sequence;
                }
            }, token);
            await AcknowledgeAsync(token);
            if (monitor != null) await monitor.RebuildAsync(true);
            logger.LogInformation("Activated index generation {Generation}", source.Name);
        }
        catch
        {
            if (monitor != null && !token.IsCancellationRequested) await monitor.RebuildAsync(false);
            // The candidate was discarded, or its changes will be applied again to the active index.
            applied.Clear();
            appliedStale = 0;
            throw;
        }
        finally
        {
            status = status with { Rebuilding = false, Active = source.Name, Generation = Index.Generation };
        }
    }

    private static void Apply(LuceneIndex index, IndexBatch batch, CancellationToken token)
    {
        foreach (var change in batch.Changes.Where(change => !change.Stale))
        {
            if (change.Document is { } document)
                index.Upsert(document, token);
            else
                index.Delete(change.Id, token);
        }
    }

    private void Track(IndexBatch batch)
    {
        applied.AddRange(batch.Changes.Select(change => change.Sequence));
        appliedStale += batch.Changes.Count(change => change.Stale);
        pending = Math.Max(pending, applied.Count);
    }

    private async Task CommitAsync(CancellationToken token)
    {
        if (applied.Count == 0)
            return;
        Index.Commit(token);
        await AcknowledgeAsync(token);
    }

    private async Task AcknowledgeAsync(CancellationToken token)
    {
        if (applied.Count == 0)
            return;
        await outbox.AcknowledgeAsync(applied, token);
        pending -= applied.Count;
        status = status with
        {
            Generation = Index.Generation,
            Checkpoint = applied[^1],
            Pending = pending,
            Stale = status.Stale + appliedStale
        };
        applied.Clear();
        appliedStale = 0;
    }
}
