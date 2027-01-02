using HearthSearch.Core.Configuration;
using HearthSearch.Core.Crawling;

namespace HearthSearch.Infrastructure.Persistence;

public sealed record CrawlDefaults(int SitePages, int SiteDepth, int OpenWebPages);

public sealed class AsyncCrawlFrontier : ICrawlFrontier, IAsyncDisposable
{
    private readonly CrawlFrontierStorage storage;
    private readonly DatabaseWorkerQueue worker;
    private readonly int batchSize;

    public AsyncCrawlFrontier(DatabaseOptions database, CrawlingOptions crawling, TimeProvider timeProvider)
    {
        var errors = database.Validate().Concat(crawling.Validate()).ToArray();
        if (errors.Length > 0)
            throw new ArgumentException(string.Join(" ", errors));

        batchSize = database.BatchSize;
        storage = new CrawlFrontierStorage(database.Path, crawling, timeProvider);
        // Frontier operations are small and frequently change the same job, so parallel
        // writers would mostly retry conflicts.
        worker = new DatabaseWorkerQueue(1, database.QueueCapacity);
    }

    public Task<CrawlDefaults> DefaultsAsync(CancellationToken token) =>
        worker.ExecuteAsync(() => storage.Defaults(token), token);

    public Task<CrawlDefaults> SetDefaultsAsync(CrawlDefaults? defaults, CancellationToken token) =>
        worker.ExecuteAsync(() => storage.SetDefaults(defaults, token), token);

    public Task<JobPage> JobsAsync(string site, string state, int page, CancellationToken token) =>
        worker.ExecuteAsync(() => storage.Jobs(site, state, page, token), token);

    public Task<JobProgress?> ProgressAsync(string id, CancellationToken token) =>
        worker.ExecuteAsync(() => storage.Progress(id, token), token);

    public Task<bool> EditAsync(string id, CrawlScope scope, CancellationToken token) =>
        worker.ExecuteAsync(() => storage.Edit(id, scope, token), token);

    public Task<FetchRequest> PrepareAsync(CrawlLease lease, CancellationToken token) =>
        worker.ExecuteAsync(() => storage.Prepare(lease, token), token);

    public Task<bool> SaveAsync(CrawlLease lease, FetchResult result, ExtractedPage? page, CancellationToken token) =>
        worker.ExecuteAsync(() => storage.Save(lease, result, page, token), token);

    public Task<CrawlJob> CreateJobAsync(
        string jobId, CrawlJobDefinition definition, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        if (definition.Seeds.Count == 0 || definition.Seeds.Count > batchSize)
            throw new ArgumentException($"A crawl job requires between 1 and {batchSize} seeds.", nameof(definition));
        if (!definition.Seeds.All(CrawlFrontierStorage.IsSupported))
            throw new ArgumentException(
                "Seeds must be absolute HTTP(S) URLs without credentials or fragments, " +
                $"and no longer than {CrawlFrontierStorage.MaximumUrlLength} characters.", nameof(definition));
        if (definition.Limits.MaximumPages < 1 || definition.Limits.MaximumDepth < 0)
            throw new ArgumentException("Crawl limits must allow at least one page and a depth of zero.", nameof(definition));

        var seeds = definition.Seeds.ToArray();
        var hosts = definition.Scope.AllowedHosts.Count > 0
            ? definition.Scope.AllowedHosts
            : seeds.Select(seed => seed.IdnHost);
        var scope = definition.Scope with { AllowedHosts = hosts.Distinct(StringComparer.OrdinalIgnoreCase).ToArray() };
        if (!seeds.All(scope.Allows))
            throw new ArgumentException("Every seed must be within the crawl scope.", nameof(definition));

        var resolved = definition with { Seeds = seeds, Scope = scope };
        return worker.ExecuteAsync(() => storage.CreateJob(jobId, resolved, cancellationToken), cancellationToken);
    }

    public Task<CrawlJob?> GetJobAsync(string jobId, CancellationToken cancellationToken) =>
        worker.ExecuteAsync(() => storage.GetJob(jobId, cancellationToken), cancellationToken);

    public Task<bool> PauseJobAsync(string jobId, CancellationToken cancellationToken) =>
        worker.ExecuteAsync(() => storage.ChangeJobStatus(
            jobId, CrawlJobStatus.Running, CrawlJobStatus.Paused, cancellationToken), cancellationToken);

    public Task<bool> ResumeJobAsync(string jobId, CancellationToken cancellationToken) =>
        worker.ExecuteAsync(() => storage.ChangeJobStatus(
            jobId, CrawlJobStatus.Paused, CrawlJobStatus.Running, cancellationToken), cancellationToken);

    public Task<bool> CancelJobAsync(string jobId, CancellationToken cancellationToken) =>
        worker.ExecuteAsync(() => storage.CancelJob(jobId, cancellationToken), cancellationToken);

    public async Task<int> EnqueueAsync(
        string jobId, IReadOnlyList<FrontierEntry> entries, CancellationToken cancellationToken)
    {
        if (entries.Any(entry => entry.Depth < 0))
            throw new ArgumentException("Depth must not be negative.", nameof(entries));

        int added = 0;
        foreach (var batch in entries.Chunk(batchSize))
            added += await worker.ExecuteAsync(
                () => storage.Enqueue(jobId, batch, cancellationToken), cancellationToken).ConfigureAwait(false);
        return added;
    }

    public Task<IReadOnlyList<CrawlLease>> LeaseAsync(int maximum, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
        return worker.ExecuteAsync(
            () => storage.Lease(Math.Min(maximum, batchSize), cancellationToken), cancellationToken);
    }

    public Task<CrawlLease?> RenewAsync(CrawlLease lease, CancellationToken cancellationToken) =>
        worker.ExecuteAsync(() => storage.Renew(lease, cancellationToken), cancellationToken);

    public Task<bool> CompleteAsync(CrawlLease lease, CancellationToken cancellationToken) =>
        worker.ExecuteAsync(() => storage.Complete(lease, cancellationToken), cancellationToken);

    public Task<LeaseFailureResult> FailAsync(CrawlLease lease, bool retryable, TimeSpan? retryAfter,
        FetchOutcome reason, CancellationToken token) =>
        worker.ExecuteAsync(() => storage.Fail(lease, retryable, retryAfter, token, reason), token);

    public Task<LeaseFailureResult> FailAsync(
        CrawlLease lease, bool retryable, TimeSpan? retryAfter, CancellationToken cancellationToken) =>
        worker.ExecuteAsync(() => storage.Fail(lease, retryable, retryAfter, cancellationToken), cancellationToken);

    public Task<bool> ReleaseAsync(CrawlLease lease, TimeSpan delay, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        return worker.ExecuteAsync(() => storage.Release(lease, delay, cancellationToken), cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await worker.DisposeAsync().ConfigureAwait(false);
        storage.Dispose();
    }
}
