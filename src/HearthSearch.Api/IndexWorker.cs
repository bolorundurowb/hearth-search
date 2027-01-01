using HearthSearch.Core.Configuration;
using HearthSearch.Indexing.Lucene;
using HearthSearch.Infrastructure.Persistence;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HearthSearch.Api;

public sealed record IndexStatus(long Generation, long Checkpoint, long Pending, long Stale, long Failures)
{
    public string Schema => IndexSchema.Version;
    public string Analyzer => IndexSchema.AnalyzerVersion;
}

public sealed class IndexWorker(IndexOutbox outbox, LuceneIndex index, IOptions<IndexingOptions> configuration,
    TimeProvider clock, ILogger<IndexWorker> logger) : BackgroundService
{
    private volatile IndexStatus status = new(0, 0, 0, 0, 0);
    public IndexStatus Status => status;

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        var options = configuration.Value;
        var refresh = clock.GetUtcNow() + options.RefreshInterval;
        var commit = clock.GetUtcNow() + options.CommitInterval;
        IndexBatch? batch = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (batch is null)
                    {
                        var next = await outbox.ReadAsync(token);
                        status = status with { Pending = next.Pending, Checkpoint = next.Checkpoint, Generation = index.Generation };
                        foreach (var change in next.Changes.Where(change => !change.Stale))
                        {
                            if (change.Document is { } document)
                                index.Upsert(document, token);
                            else
                                index.Delete(change.Id, token);
                        }
                        if (next.Changes.Count > 0)
                            batch = next;
                    }
                    var now = clock.GetUtcNow();
                    if (now >= refresh)
                    {
                        index.Refresh(token);
                        refresh = now + options.RefreshInterval;
                    }
                    if (now >= commit || batch?.Pending > batch?.Changes.Count)
                    {
                        if (batch is not null)
                        {
                            await CommitAsync(batch, token);
                            batch = null;
                        }
                        commit = now + options.CommitInterval;
                    }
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
            if (batch is not null)
                await CommitAsync(batch, CancellationToken.None);
        }
    }

    private async Task CommitAsync(IndexBatch batch, CancellationToken token)
    {
        index.Commit(token);
        await outbox.AcknowledgeAsync(batch, token);
        status = status with
        {
            Generation = index.Generation,
            Checkpoint = batch.Changes[^1].Sequence,
            Pending = batch.Pending - batch.Changes.Count,
            Stale = status.Stale + batch.Changes.Count(change => change.Stale)
        };
    }
}
