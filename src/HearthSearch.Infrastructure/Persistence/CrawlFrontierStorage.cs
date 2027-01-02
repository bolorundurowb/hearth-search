using System.Data.Common;
using System.Text.Json;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Crawling;

namespace HearthSearch.Infrastructure.Persistence;

// Invoke on one dedicated database worker. The host rotation is not thread-safe.
internal sealed partial class CrawlFrontierStorage(string path, CrawlingOptions options, TimeProvider timeProvider)
    : IDisposable
{
    internal const int MaximumUrlLength = 2048;

    // Listing hosts reads every due row. Small queues are always listed afresh. Larger ones reuse the
    // list for a time proportional to their size, which keeps the cost to a small share of each second.
    private const int SmallQueue = 1000;
    private const int DueRowsPerSecondOfReuse = 15000;
    private List<string> dueHosts = [];
    private long dueHostsExpireAt;

    private string lastLeasedHost = "";

    // Turso replays its transaction log when the first connection in a process opens. Keeping one
    // idle connection avoids repeating that work, which grows with the log, for every operation.
    private DbConnection? idleConnection;

    private long Now => timeProvider.GetUtcNow().ToUnixTimeMilliseconds();

    private CrawlDefaults DeploymentDefaults =>
        new(Math.Min(100, options.MaximumPageBudget), 3, options.OpenWebPageBudget);

    public CrawlDefaults Defaults(CancellationToken token) => ReadSnapshot(connection =>
    {
        var defaults = DeploymentDefaults;
        Read(connection, "SELECT site_pages, site_depth, open_web_pages FROM crawl_defaults WHERE id = 1",
            row => defaults = new(
                Math.Min(row.GetInt32(0), options.MaximumPageBudget),
                row.GetInt32(1),
                Math.Min(row.GetInt32(2), options.MaximumPageBudget)));
        return defaults;
    }, token);

    public CrawlDefaults SetDefaults(CrawlDefaults? defaults, CancellationToken token) => Write(connection =>
    {
        DatabaseConnection.Execute(connection, "DELETE FROM crawl_defaults WHERE id = 1");
        token.ThrowIfCancellationRequested();
        if (defaults == null) return DeploymentDefaults;
        DatabaseConnection.Execute(connection, """
            INSERT INTO crawl_defaults(id, site_pages, site_depth, open_web_pages)
            VALUES(1, $pages, $depth, $budget)
            """, ("$pages", defaults.SitePages), ("$depth", defaults.SiteDepth), ("$budget", defaults.OpenWebPages));
        return defaults;
    }, token);

    public CrawlJob CreateJob(string jobId, CrawlJobDefinition definition, CancellationToken cancellationToken) =>
        Write(connection =>
        {
            if (ReadJob(connection, jobId) is { } existing)
                return existing;

            if (definition.Scope.IntervalHours != null)
            {
                string? owner = null;
                foreach (var seed in definition.Seeds)
                {
                    Read(connection, """
                        SELECT j.id FROM crawl_frontier f JOIN crawl_jobs j ON f.job_id = j.id
                        WHERE f.url = $url AND j.status IN ('running','paused')
                        """, row => owner = row.GetString(0), ("$url", seed.AbsoluteUri));
                    if (owner != null) break;
                }
                if (owner != null) return ReadJob(connection, owner)!;
            }
            DatabaseConnection.Execute(connection, """
                INSERT INTO crawl_jobs (id, seed_configuration, scope, limits, status)
                VALUES ($id, $seeds, $scope, $limits, 'running')
                """, ("$id", jobId),
                ("$seeds", JsonSerializer.Serialize(definition.Seeds.Select(seed => seed.AbsoluteUri))),
                ("$scope", JsonSerializer.Serialize(definition.Scope)),
                ("$limits", JsonSerializer.Serialize(definition.Limits)));
            DatabaseConnection.Execute(connection,
                "INSERT INTO crawl_activity(job_id,site,started) VALUES ($id,$site,$now)",
                ("$id", jobId), ("$site", definition.Seeds[0].IdnHost), ("$now", Now));
            AddEntries(connection, jobId, definition,
                definition.Seeds.Select(seed => new FrontierEntry(seed, 0, DueAt: definition.Scope.FirstVisit)), cancellationToken);
            CompleteJobIfFinished(connection, jobId);
            return ReadJob(connection, jobId)!;
        }, cancellationToken);

    public CrawlJob? GetJob(string jobId, CancellationToken cancellationToken) =>
        ReadSnapshot(connection => ReadJob(connection, jobId), cancellationToken);

    public bool ChangeJobStatus(
        string jobId, CrawlJobStatus from, CrawlJobStatus to, CancellationToken cancellationToken) =>
        Write(connection => Change(connection,
            "UPDATE crawl_jobs SET status = $to WHERE id = $id AND status = $from",
            ("$id", jobId), ("$from", StatusName(from)), ("$to", StatusName(to))) == 1, cancellationToken);

    public bool CancelJob(string jobId, CancellationToken cancellationToken) =>
        Write(connection =>
        {
            if (Change(connection, """
                UPDATE crawl_jobs SET status = 'cancelled' WHERE id = $id AND status IN ('running', 'paused')
                """, ("$id", jobId)) == 0)
                return false;

            DatabaseConnection.Execute(connection, """
                UPDATE crawl_frontier SET status = 'cancelled', lease_token = NULL, lease_expires_at = NULL
                WHERE job_id = $id AND status IN ('pending', 'leased')
                """, ("$id", jobId));
            StoreFinalStatistics(connection, jobId);
            return true;
        }, cancellationToken);

    public int Enqueue(string jobId, IReadOnlyList<FrontierEntry> entries, CancellationToken cancellationToken) =>
        Write(connection =>
        {
            LockJob(connection, jobId);
            var job = ReadJob(connection, jobId, countEntries: false)
                ?? throw new InvalidOperationException("The crawl job does not exist.");
            return job.Status is CrawlJobStatus.Running or CrawlJobStatus.Paused
                ? AddEntries(connection, jobId, job.Definition, entries, cancellationToken)
                : 0;
        }, cancellationToken);

    public IReadOnlyList<CrawlLease> Lease(int maximum, CancellationToken cancellationToken)
    {
        var leases = Write<List<CrawlLease>>(connection =>
        {
            long now = Now;
            RecoverExpiredLeases(connection, now);

            var active = new Dictionary<string, int>(StringComparer.Ordinal);
            Read(connection, "SELECT host, COUNT(*) FROM crawl_frontier WHERE status = 'leased' GROUP BY host",
                reader => active[reader.GetString(0)] = reader.GetInt32(1));

            if (dueHosts.Count == 0 || now >= dueHostsExpireAt)
                ListDueHosts(connection, now);

            // Start after the host served last, so a small lease request does not
            // repeatedly favour the same hosts.
            var rotation = dueHosts
                .Where(host => active.GetValueOrDefault(host) < options.PerHostConcurrency)
                .OrderBy(host => string.CompareOrdinal(host, lastLeasedHost) <= 0)
                .ThenBy(host => host, StringComparer.Ordinal)
                .Take(maximum)
                .ToList();

            var candidates = new List<Queue<Candidate>>();
            foreach (string host in rotation)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int available = Math.Min(maximum, options.PerHostConcurrency - active.GetValueOrDefault(host));
                var queue = new Queue<Candidate>();
                Read(connection, """
                    SELECT f.url, f.job_id, f.depth, f.attempt_count
                    FROM crawl_frontier f JOIN crawl_jobs j ON j.id = f.job_id
                    WHERE f.status = 'pending' AND f.due_at <= $now AND f.host = $host AND j.status = 'running'
                    ORDER BY f.priority DESC, f.due_at LIMIT $available
                    """, reader => queue.Enqueue(new Candidate(host, reader.GetString(0), reader.GetString(1),
                        reader.GetInt32(2), reader.GetInt32(3))),
                    ("$now", now), ("$host", host), ("$available", available));
                if (queue.Count == 0)
                    dueHosts.Remove(host);
                candidates.Add(queue);
            }

            var selected = new List<CrawlLease>();
            while (selected.Count < maximum && candidates.Any(queue => queue.Count > 0))
            {
                foreach (var queue in candidates)
                {
                    if (selected.Count == maximum)
                        break;
                    if (queue.TryDequeue(out var candidate))
                        selected.Add(TakeLease(connection, candidate, now));
                }
            }

            return selected;
        }, cancellationToken);

        if (leases.Count > 0)
            lastLeasedHost = leases[^1].Url.IdnHost;
        return leases;
    }

    public CrawlLease? Renew(CrawlLease lease, CancellationToken cancellationToken) =>
        Write(connection =>
        {
            long expiresAt = Now + (long)options.LeaseDuration.TotalMilliseconds;
            return UpdateLease(connection, lease, "lease_expires_at = $expires", ("$expires", expiresAt))
                ? lease with { ExpiresAt = DateTimeOffset.FromUnixTimeMilliseconds(expiresAt) }
                : null;
        }, cancellationToken);

    public bool Complete(CrawlLease lease, CancellationToken cancellationToken) =>
        Write(connection => Finish(connection, lease, "completed"), cancellationToken);

    public LeaseFailureResult Fail(
        CrawlLease lease, bool retryable, TimeSpan? retryAfter, CancellationToken cancellationToken,
        FetchOutcome reason = FetchOutcome.TransientError) =>
        Write(connection =>
        {
            bool exhausted = !retryable || lease.Attempt >= options.MaximumAttempts;
            int? hours = exhausted ? ReadJob(connection, lease.JobId, false)?.Definition.Scope.IntervalHours : null;
            bool terminal = exhausted && hours == null;
            var delay = hours.HasValue ? TimeSpan.FromHours(hours.Value) : RetryDelay(lease.Attempt);
            if (retryAfter > delay) delay = retryAfter.Value;
            bool accepted = terminal ? Finish(connection, lease, "failed") :
                ReturnToQueue(connection, lease, delay, exhausted ? "0" : "attempt_count");
            if (!accepted) return LeaseFailureResult.LeaseLost;
            RecordFailure(connection, lease.JobId, lease.Url.IdnHost, reason);
            return terminal ? LeaseFailureResult.Failed : LeaseFailureResult.RetryScheduled;
        }, cancellationToken);

    public bool Release(CrawlLease lease, TimeSpan delay, CancellationToken cancellationToken) =>
        Write(connection => ReturnToQueue(connection, lease, delay, "attempt_count - 1"), cancellationToken);

    public void Dispose() => idleConnection?.Dispose();

    private T Write<T>(Func<DbConnection, T> operation, CancellationToken cancellationToken)
    {
        idleConnection ??= DatabaseConnection.Open(path);
        return DatabaseTransaction.Write(path, operation, cancellationToken);
    }

    private T ReadSnapshot<T>(Func<DbConnection, T> operation, CancellationToken cancellationToken)
    {
        idleConnection ??= DatabaseConnection.Open(path);
        return DatabaseTransaction.Read(path, operation, cancellationToken);
    }

    private TimeSpan RetryDelay(int attempt)
    {
        double maximum = Math.Min(options.RetryMaximumDelay.TotalMilliseconds,
            options.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1));
        return TimeSpan.FromMilliseconds(maximum * (0.5 + Random.Shared.NextDouble() / 2));
    }

    private void RecoverExpiredLeases(DbConnection connection, long now)
    {
        var exhausted = new List<(string Url, string JobId, string Host)>();
        Read(connection, """
            SELECT url, job_id, host FROM crawl_frontier
            WHERE status = 'leased' AND lease_expires_at <= $now AND attempt_count >= $maximum
            """, reader => exhausted.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2))),
            ("$now", now), ("$maximum", options.MaximumAttempts));
        foreach (var (url, jobId, host) in exhausted)
        {
            LockJob(connection, jobId);
            // A recurring site tries again at its next interval instead of dropping the URL.
            int? hours = ReadJob(connection, jobId, countEntries: false)?.Definition.Scope.IntervalHours;
            DatabaseConnection.Execute(connection, hours is null
                ? "UPDATE crawl_frontier SET status = 'failed', lease_token = NULL, lease_expires_at = NULL WHERE url = $url"
                : """
                  UPDATE crawl_frontier SET status = 'pending', lease_token = NULL, lease_expires_at = NULL,
                      attempt_count = 0, due_at = $due
                  WHERE url = $url
                  """, hours is null
                ? [("$url", url)]
                : [("$url", url), ("$due", now + (long)TimeSpan.FromHours(hours.Value).TotalMilliseconds)]);
            RecordFailure(connection, jobId, host, FetchOutcome.TransientError);
            CompleteJobIfFinished(connection, jobId);
        }
        DatabaseConnection.Execute(connection, """
            UPDATE crawl_frontier SET status = 'pending', lease_token = NULL, lease_expires_at = NULL
            WHERE status = 'leased' AND lease_expires_at <= $now
            """, ("$now", now));
    }

    private void RecordFailure(DbConnection connection, string jobId, string host, FetchOutcome reason)
    {
        DatabaseConnection.Execute(connection, """
            INSERT INTO crawl_failures(job_id,host,reason,occurred) VALUES($id,$host,$reason,$now)
            """, ("$id", jobId), ("$host", host), ("$reason", reason.ToString()), ("$now", Now));
        DatabaseConnection.Execute(connection, """
            DELETE FROM crawl_failures WHERE job_id = $id AND id NOT IN
            (SELECT id FROM crawl_failures WHERE job_id = $id ORDER BY id DESC LIMIT 20)
            """, ("$id", jobId));
    }

    private void ListDueHosts(DbConnection connection, long now)
    {
        var hosts = new List<string>();
        long dueRows = 0;
        Read(connection, """
            SELECT f.host, COUNT(*) FROM crawl_frontier f JOIN crawl_jobs j ON j.id = f.job_id
            WHERE f.status = 'pending' AND f.due_at <= $now AND j.status = 'running' GROUP BY f.host
            """, reader =>
            {
                hosts.Add(reader.GetString(0));
                dueRows += reader.GetInt64(1);
            }, ("$now", now));
        dueHosts = hosts;
        dueHostsExpireAt = dueRows <= SmallQueue ? now : now + dueRows * 1000 / DueRowsPerSecondOfReuse;
    }

    private CrawlLease TakeLease(DbConnection connection, Candidate candidate, long now)
    {
        long expiresAt = now + (long)options.LeaseDuration.TotalMilliseconds;
        string token = Guid.NewGuid().ToString("N");
        DatabaseConnection.Execute(connection, """
            UPDATE crawl_frontier SET status = 'leased', lease_token = $token, lease_expires_at = $expires,
                attempt_count = attempt_count + 1
            WHERE url = $url AND status = 'pending'
            """, ("$url", candidate.Url), ("$token", token), ("$expires", expiresAt));
        return new CrawlLease(new Uri(candidate.Url), candidate.JobId, candidate.Depth, candidate.Attempts + 1,
            token, DateTimeOffset.FromUnixTimeMilliseconds(expiresAt));
    }

    private bool ReturnToQueue(DbConnection connection, CrawlLease lease, TimeSpan delay, string attempts) =>
        UpdateLease(connection, lease,
            $"status = 'pending', due_at = $due, attempt_count = {attempts}, lease_token = NULL, lease_expires_at = NULL",
            ("$due", Now + (long)delay.TotalMilliseconds));

    private static bool Finish(DbConnection connection, CrawlLease lease, string status)
    {
        LockJob(connection, lease.JobId);
        if (!UpdateLease(connection, lease, "status = $status, lease_token = NULL, lease_expires_at = NULL",
            ("$status", status)))
            return false;
        CompleteJobIfFinished(connection, lease.JobId);
        return true;
    }

    private static bool UpdateLease(
        DbConnection connection, CrawlLease lease, string assignments, params (string, object)[] parameters) =>
        Change(connection,
            $"UPDATE crawl_frontier SET {assignments} WHERE url = $url AND status = 'leased' AND lease_token = $token",
            [.. parameters, ("$url", lease.Url.AbsoluteUri), ("$token", lease.Token)]) == 1;

    // Job completion depends on the state of other frontier rows. Writing the job row makes
    // overlapping transactions for the same job conflict, so neither acts on stale rows.
    private static void LockJob(DbConnection connection, string jobId) =>
        DatabaseConnection.Execute(connection,
            "UPDATE crawl_jobs SET status = status WHERE id = $id", ("$id", jobId));

    private static void CompleteJobIfFinished(DbConnection connection, string jobId)
    {
        bool hasWork = false;
        foreach (string status in new[] { "pending", "leased" })
            Read(connection, "SELECT 1 FROM crawl_frontier WHERE job_id = $id AND status = $status LIMIT 1",
                _ => hasWork = true, ("$id", jobId), ("$status", status));
        if (hasWork)
            return;
        if (Change(connection, """
            UPDATE crawl_jobs SET status = 'completed' WHERE id = $id AND status IN ('running', 'paused')
            """, ("$id", jobId)) == 1)
            StoreFinalStatistics(connection, jobId);
    }

    // A later job can take over the URLs of a finished job, so the final counts are kept on the job.
    private static void StoreFinalStatistics(DbConnection connection, string jobId) =>
        DatabaseConnection.Execute(connection, "UPDATE crawl_jobs SET statistics = $statistics WHERE id = $id",
            ("$id", jobId), ("$statistics", JsonSerializer.Serialize(CountEntries(connection, jobId))));

    private int AddEntries(DbConnection connection, string jobId, CrawlJobDefinition definition,
        IEnumerable<FrontierEntry> entries, CancellationToken cancellationToken)
    {
        long remaining = definition.Limits.MaximumPages;
        Read(connection, "SELECT accepted_urls FROM crawl_jobs WHERE id = $id",
            reader => remaining -= reader.GetInt64(0), ("$id", jobId));
        int added = 0;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (added >= remaining)
                break;
            if (!(entry.Depth > definition.Limits.MaximumDepth) && IsSupported(entry.Url) &&
                definition.Scope.Allows(entry.Url) && AddEntry(connection, jobId, entry))
                added++;
        }

        DatabaseConnection.Execute(connection,
            "UPDATE crawl_jobs SET accepted_urls = accepted_urls + $added WHERE id = $id",
            ("$id", jobId), ("$added", added));
        return added;
    }

    private bool AddEntry(DbConnection connection, string jobId, FrontierEntry entry)
    {
        string url = entry.Url.AbsoluteUri;
        string? ownerStatus = null;
        Read(connection, """
            SELECT j.status FROM crawl_frontier f JOIN crawl_jobs j ON j.id = f.job_id WHERE f.url = $url
            """, reader => ownerStatus = reader.GetString(0), ("$url", url));
        if (ownerStatus is "running" or "paused")
            return false;

        string sql = ownerStatus is null
            ? """
              INSERT INTO crawl_frontier (url, job_id, host, priority, due_at, status, depth)
              VALUES ($url, $job, $host, $priority, $due, 'pending', $depth)
              """
            : """
              UPDATE crawl_frontier SET job_id = $job, host = $host, priority = $priority, due_at = $due,
                  status = 'pending', depth = $depth, attempt_count = 0
              WHERE url = $url
              """;
        DatabaseConnection.Execute(connection, sql, ("$url", url), ("$job", jobId), ("$host", entry.Url.IdnHost),
            ("$priority", entry.Priority), ("$due", entry.DueAt?.ToUnixTimeMilliseconds() ?? Now),
            ("$depth", entry.Depth));
        return true;
    }

    internal static bool IsSupported(Uri url) =>
        url.IsAbsoluteUri && (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps) &&
        url.UserInfo.Length == 0 && url.Fragment.Length == 0 && url.AbsoluteUri.Length <= MaximumUrlLength;

    // Counting reads every frontier row of the job, so callers that need only its definition or status skip it.
    private static CrawlJob? ReadJob(DbConnection connection, string jobId, bool countEntries = true)
    {
        CrawlJob? job = null;
        string storedStatistics = "";
        Read(connection, "SELECT seed_configuration, scope, limits, status, statistics FROM crawl_jobs WHERE id = $id",
            reader =>
            {
                var seeds = JsonSerializer.Deserialize<string[]>(reader.GetString(0))!;
                var definition = new CrawlJobDefinition(seeds.Select(seed => new Uri(seed)).ToArray(),
                    JsonSerializer.Deserialize<CrawlScope>(reader.GetString(1))!,
                    JsonSerializer.Deserialize<CrawlLimits>(reader.GetString(2))!);
                storedStatistics = reader.GetString(4);
                job = new CrawlJob(jobId, definition, Enum.Parse<CrawlJobStatus>(reader.GetString(3), ignoreCase: true),
                    new CrawlStatistics(0, 0, 0, 0, 0));
            }, ("$id", jobId));
        if (job is null || !countEntries)
            return job;

        return job with
        {
            Statistics = job.Status is CrawlJobStatus.Running or CrawlJobStatus.Paused
                ? CountEntries(connection, jobId)
                : JsonSerializer.Deserialize<CrawlStatistics>(storedStatistics)!,
        };
    }

    private static CrawlStatistics CountEntries(DbConnection connection, string jobId)
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        Read(connection, "SELECT status, COUNT(*) FROM crawl_frontier WHERE job_id = $id GROUP BY status",
            reader => counts[reader.GetString(0)] = reader.GetInt64(1), ("$id", jobId));
        return new CrawlStatistics(counts.GetValueOrDefault("pending"), counts.GetValueOrDefault("leased"),
            counts.GetValueOrDefault("completed"), counts.GetValueOrDefault("failed"),
            counts.GetValueOrDefault("cancelled") + counts.GetValueOrDefault("excluded"));
    }

    private static string StatusName(CrawlJobStatus status) => status.ToString().ToLowerInvariant();

    private static int Change(DbConnection connection, string sql, params (string, object)[] parameters)
    {
        using var command = DatabaseConnection.Command(connection, sql, parameters);
        return command.ExecuteNonQuery();
    }

    private static void Read(DbConnection connection, string sql, Action<DbDataReader> readRow,
        params (string, object)[] parameters)
    {
        using var command = DatabaseConnection.Command(connection, sql, parameters);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            readRow(reader);
    }

    private sealed record Candidate(string Host, string Url, string JobId, int Depth, int Attempts);
}
