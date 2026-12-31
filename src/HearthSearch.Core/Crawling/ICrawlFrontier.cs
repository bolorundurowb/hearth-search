namespace HearthSearch.Core.Crawling;

/// <param name="Priority">Higher values are leased first within a host.</param>
/// <param name="DueAt">Earliest time the URL may be leased, or null for immediately.</param>
public sealed record FrontierEntry(Uri Url, int Depth, int Priority = 0, DateTimeOffset? DueAt = null);

/// <summary>
/// Temporary ownership of one URL. The token is replaced each time the URL is leased, so a worker
/// holding an older lease cannot change the outcome of a newer one.
/// </summary>
public sealed record CrawlLease(
    Uri Url, string JobId, int Depth, int Attempt, string Token, DateTimeOffset ExpiresAt);

public enum LeaseFailureResult
{
    /// <summary>The lease had already been replaced, cancelled or finished. Nothing was changed.</summary>
    LeaseLost,
    RetryScheduled,
    Failed,
}

/// <summary>
/// Durable crawl jobs and their queued URLs. Every operation is committed before its task completes.
/// </summary>
public interface ICrawlFrontier
{
    /// <summary>
    /// Creates a job and accepts its seeds atomically. Returns the existing job when the ID is already in use.
    /// </summary>
    Task<CrawlJob> CreateJobAsync(string jobId, CrawlJobDefinition definition, CancellationToken cancellationToken);

    Task<CrawlJob?> GetJobAsync(string jobId, CancellationToken cancellationToken);

    /// <summary>
    /// Stops new leases for a running job. URLs that are already leased may still finish.
    /// </summary>
    Task<bool> PauseJobAsync(string jobId, CancellationToken cancellationToken);

    Task<bool> ResumeJobAsync(string jobId, CancellationToken cancellationToken);

    /// <summary>
    /// Ends a running or paused job and invalidates its outstanding leases.
    /// </summary>
    Task<bool> CancelJobAsync(string jobId, CancellationToken cancellationToken);

    /// <summary>
    /// Accepts URLs that satisfy the job's scope and limits, and returns how many were added.
    /// Enqueue links found on a page before completing that page's lease. Otherwise the job can
    /// appear to have no remaining work and be marked as completed.
    /// </summary>
    Task<int> EnqueueAsync(string jobId, IReadOnlyList<FrontierEntry> entries, CancellationToken cancellationToken);

    /// <summary>
    /// Recovers expired leases, then leases due URLs from running jobs, taking turns between hosts.
    /// </summary>
    Task<IReadOnlyList<CrawlLease>> LeaseAsync(int maximum, CancellationToken cancellationToken);

    /// <summary>
    /// Extends a lease. Returns null when the lease has been lost and the work should stop.
    /// </summary>
    Task<CrawlLease?> RenewAsync(CrawlLease lease, CancellationToken cancellationToken);

    Task<bool> CompleteAsync(CrawlLease lease, CancellationToken cancellationToken);

    /// <summary>
    /// Records a failed attempt. A retryable failure is rescheduled until the attempt limit is reached,
    /// waiting for at least <paramref name="retryAfter"/> when it is given.
    /// </summary>
    Task<LeaseFailureResult> FailAsync(
        CrawlLease lease, bool retryable, TimeSpan? retryAfter, CancellationToken cancellationToken);

    /// <summary>
    /// Returns unattempted work to the queue without counting an attempt, for example during shutdown.
    /// </summary>
    Task<bool> ReleaseAsync(CrawlLease lease, TimeSpan delay, CancellationToken cancellationToken);
}
