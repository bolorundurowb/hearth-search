using System.Data.Common;
using System.Text.Json;
using HearthSearch.Core.Crawling;

namespace HearthSearch.Infrastructure.Persistence;

public sealed record JobSummary(string Id, string Site, string State, long? Started, long? Visits, long? LastVisit, long? NextVisit);
public sealed record VisitFailure(string JobId, string Host, string Reason, long Occurred);
public sealed record JobPage(List<JobSummary> Jobs, bool More, long Active, List<VisitFailure> Failures);
public sealed record JobProgress(CrawlJob Job, long? Visits, long? LastVisit, long? NextVisit, string? FirstDocument,
    List<VisitFailure> Failures, long Due, int HostCount, List<HostProgress> Hosts);
public sealed record HostProgress(string Host, long Accepted, long Due);

internal sealed partial class CrawlFrontierStorage
{
    private static List<VisitFailure> Failures(DbConnection connection, string? id)
    {
        var failures = new List<VisitFailure>();
        Read(connection, """
            SELECT job_id, host, reason, occurred FROM crawl_failures
            WHERE $id = '' OR job_id = $id ORDER BY id DESC LIMIT 10
            """, row => failures.Add(new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetInt64(3))),
            ("$id", id ?? ""));
        return failures;
    }

    public JobPage Jobs(string site, string state, int page, CancellationToken token) =>
        ReadSnapshot(connection =>
        {
            const int size = 10;
            var jobs = new List<JobSummary>();
            Read(connection, """
                SELECT j.id, j.seed_configuration, j.status, a.started, a.visits, a.last_visit,
                    (SELECT MIN(due_at) FROM crawl_frontier WHERE job_id = j.id AND status = 'pending')
                FROM crawl_jobs j LEFT JOIN crawl_activity a ON j.id = a.job_id
                WHERE ($state = '' OR j.status = $state)
                  AND ($site = '' OR a.site = $site OR (a.site IS NULL AND
                     (j.seed_configuration LIKE $http OR j.seed_configuration LIKE $https)))
                ORDER BY j.rowid DESC LIMIT 11 OFFSET $offset
                """, row =>
            {
                var seed = JsonSerializer.Deserialize<string[]>(row.GetString(1))![0];
                jobs.Add(new(row.GetString(0), new Uri(seed).Authority, row.GetString(2),
                    Optional(row, 3), Optional(row, 4), Optional(row, 5), Optional(row, 6)));
            }, ("$state", state), ("$site", site), ("$http", "[\"http://" + site + "/%"),
                ("$https", "[\"https://" + site + "/%"), ("$offset", (page - 1) * size));
            token.ThrowIfCancellationRequested();
            long active = 0;
            Read(connection, "SELECT COUNT(*) FROM crawl_jobs WHERE status = 'running'", row => active = row.GetInt64(0));
            token.ThrowIfCancellationRequested();
            return new JobPage(jobs.Take(size).ToList(), jobs.Count > size, active, Failures(connection, null));
        }, token);

    private static long? Optional(DbDataReader row, int column) => row.IsDBNull(column) ? null : row.GetInt64(column);

    public JobProgress? Progress(string id, CancellationToken token) =>
        ReadSnapshot(connection =>
        {
            var job = ReadJob(connection, id);
            if (job == null) return null;
            token.ThrowIfCancellationRequested();
            long? visits = null, last = null, next = null;
            string? document = null;
            Read(connection, "SELECT visits,last_visit,first_document FROM crawl_activity WHERE job_id = $id",
                row =>
                {
                    visits = row.GetInt64(0);
                    last = Optional(row, 1);
                    document = row.IsDBNull(2) ? null : row.GetString(2);
                }, ("$id", id));
            if (job.Status is CrawlJobStatus.Running or CrawlJobStatus.Paused)
                Read(connection, "SELECT MIN(due_at) FROM crawl_frontier WHERE job_id = $id AND status = 'pending'",
                    row => next = Optional(row, 0), ("$id", id));
            token.ThrowIfCancellationRequested();
            var hosts = new List<HostProgress>();
            Read(connection, """
                SELECT host, COUNT(*), SUM(CASE WHEN status = 'pending' AND due_at <= $now THEN 1 ELSE 0 END)
                FROM crawl_frontier WHERE job_id = $id AND status <> 'excluded' GROUP BY host
                """, row => hosts.Add(new(row.GetString(0), row.GetInt64(1), row.GetInt64(2))),
                ("$id", id), ("$now", Now));
            token.ThrowIfCancellationRequested();
            var largest = hosts.OrderByDescending(host => host.Accepted)
                .ThenBy(host => host.Host, StringComparer.Ordinal).Take(10).ToList();
            return new JobProgress(job, visits, last, next, document, Failures(connection, id),
                hosts.Sum(host => host.Due), hosts.Count, largest);
        }, token);

    public bool Edit(string id, CrawlScope scope, CancellationToken token) =>
        Write(connection =>
        {
            var job = ReadJob(connection, id, false);
            if (job == null || job.Status is not (CrawlJobStatus.Running or CrawlJobStatus.Paused) ||
                job.Definition.Seeds.Count == 0 || !job.Definition.Seeds.All(scope.Allows) ||
                !job.Definition.Seeds.Select(seed => seed.IdnHost).Distinct(StringComparer.OrdinalIgnoreCase)
                    .All(host => scope.AllowedHosts.Contains(host, StringComparer.OrdinalIgnoreCase)))
                return false;

            DatabaseConnection.Execute(connection, "UPDATE crawl_jobs SET scope = $scope WHERE id = $id",
                ("$id", id), ("$scope", JsonSerializer.Serialize(scope)));
            // Preserve retry deadlines and lease tokens for unaffected work. Excluded
            // rows keep their original slot so re-enabling a path cannot bypass limits.
            string after = "";
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var batch = new List<(string Url, string State)>();
                Read(connection, """
                    SELECT url,status FROM crawl_frontier WHERE job_id = $id AND url > $after
                    AND status IN ('pending','leased','excluded') ORDER BY url LIMIT 256
                    """, row => batch.Add((row.GetString(0), row.GetString(1))), ("$id", id), ("$after", after));
                foreach (var (url, state) in batch)
                {
                    token.ThrowIfCancellationRequested();
                    bool allowed = scope.Allows(new Uri(url));
                    if (allowed == (state != "excluded")) continue;
                    DatabaseConnection.Execute(connection, """
                        UPDATE crawl_frontier SET status = $state, lease_token = NULL, lease_expires_at = NULL
                        WHERE job_id = $id AND url = $url
                        """, ("$state", allowed ? "pending" : "excluded"), ("$id", id), ("$url", url));
                }
                if (batch.Count < 256) break;
                after = batch[^1].Url;
            }
            if (scope.FirstVisit is { } due)
                DatabaseConnection.Execute(connection, """
                    UPDATE crawl_frontier SET due_at = $due
                    WHERE job_id = $id AND status = 'pending' AND attempt_count = 0
                    """, ("$id", id), ("$due", due.ToUnixTimeMilliseconds()));
            dueHostsExpireAt = 0;
            CompleteJobIfFinished(connection, id);
            return true;
        }, token);
}
