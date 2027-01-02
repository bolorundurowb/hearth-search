using HearthSearch.Core.Configuration;

namespace HearthSearch.Infrastructure.Persistence;

public sealed record AuditEntry(long Occurred, string Actor, string Action, string Outcome);
public sealed record OperatorAlert(string Id, string Kind, long Opened, long? Acknowledged, long? Recovered);
public sealed record Operations(IReadOnlyList<OperatorAlert> Alerts, IReadOnlyList<AuditEntry> Audit);

public sealed class OperatorJournal(DatabaseOptions database, BrowserOptions options, TimeProvider clock) : IAsyncDisposable
{
    // Serialize transitions and acknowledgements so each condition has at most one active incident.
    private readonly DatabaseWorkerQueue queue = new(1, database.QueueCapacity);
    private long Now => clock.GetUtcNow().ToUnixTimeMilliseconds();
    private long Cutoff => clock.GetUtcNow().AddDays(-options.AuditRetentionDays).ToUnixTimeMilliseconds();

    public Task<string> BeginAsync(string actor, string action, CancellationToken token) =>
        queue.ExecuteAsync(() => DatabaseTransaction.Write(database.Path, connection =>
        {
            string id = Guid.NewGuid().ToString("N");
            DatabaseConnection.Execute(connection, """
                INSERT INTO operator_audit(id, occurred, actor, action, outcome)
                VALUES ($id, $now, $actor, $action, 'Pending')
                """, ("$id", id), ("$now", Now), ("$actor", actor), ("$action", action));
            return id;
        }, token), token);

    public Task FinishAsync(string id, string outcome) =>
        queue.ExecuteAsync(() => DatabaseTransaction.Write(database.Path, connection =>
        {
            DatabaseConnection.Execute(connection, "UPDATE operator_audit SET outcome = $outcome WHERE id = $id",
                ("$outcome", outcome), ("$id", id));
            return true;
        }, CancellationToken.None), CancellationToken.None);

    public Task<bool> AcknowledgeAsync(string id, CancellationToken token) =>
        queue.ExecuteAsync(() => DatabaseTransaction.Write(database.Path, connection =>
        {
            using var command = DatabaseConnection.Command(connection, """
                UPDATE operator_alerts SET acknowledged = $now
                WHERE id = $id AND acknowledged IS NULL AND recovered IS NULL
                """, ("$now", Now), ("$id", id));
            return command.ExecuteNonQuery() == 1;
        }, token), token);

    public Task<Operations> ReadAsync(CancellationToken token, bool summary = false) =>
        queue.ExecuteAsync(() => DatabaseTransaction.Read(database.Path, connection =>
        {
            var alerts = new List<OperatorAlert>();
            using (var command = DatabaseConnection.Command(connection, """
                SELECT id, kind, opened, acknowledged, recovered FROM operator_alerts
                WHERE recovered IS NULL OR recovered >= $cutoff
                ORDER BY recovered IS NOT NULL, recovered DESC, opened DESC LIMIT $limit
                """, ("$cutoff", Cutoff), ("$limit", summary ? 4 : 50)))
            using (var row = command.ExecuteReader())
                while (row.Read())
                {
                    token.ThrowIfCancellationRequested();
                    alerts.Add(new(row.GetString(0), row.GetString(1), row.GetInt64(2),
                        row.IsDBNull(3) ? null : row.GetInt64(3), row.IsDBNull(4) ? null : row.GetInt64(4)));
                }

            token.ThrowIfCancellationRequested();
            if (summary) return new Operations(alerts, []);
            var audit = new List<AuditEntry>();
            using (var command = DatabaseConnection.Command(connection, """
                SELECT occurred, actor, action, outcome FROM operator_audit
                WHERE occurred >= $cutoff ORDER BY occurred DESC LIMIT 100
                """, ("$cutoff", Cutoff)))
            using (var row = command.ExecuteReader())
                while (row.Read())
                {
                    token.ThrowIfCancellationRequested();
                    audit.Add(new(row.GetInt64(0), row.GetString(1), row.GetString(2), row.GetString(3)));
                }
            return new Operations(alerts, audit);
        }, token), token);

    public Task<bool> ObserveAsync(string kind, bool failing, CancellationToken token) =>
        queue.ExecuteAsync(() =>
        {
            var active = DatabaseTransaction.Read(database.Path, connection =>
            {
                using var command = DatabaseConnection.Command(connection,
                    "SELECT id FROM operator_alerts WHERE kind = $kind AND recovered IS NULL LIMIT 1", ("$kind", kind));
                return command.ExecuteScalar() as string;
            }, token);
            if ((active != null) == failing) return false;
            return DatabaseTransaction.Write(database.Path, connection =>
            {
                if (failing)
                    DatabaseConnection.Execute(connection,
                        "INSERT INTO operator_alerts(id, kind, opened) VALUES ($id, $kind, $now)",
                        ("$id", Guid.NewGuid().ToString("N")), ("$kind", kind), ("$now", Now));
                else
                    DatabaseConnection.Execute(connection,
                        "UPDATE operator_alerts SET recovered = $now WHERE id = $id", ("$now", Now), ("$id", active!));
                return true;
            }, token);
        }, token);

    public Task<(bool Crawl, bool Lag)> SampleAsync(CancellationToken token) =>
        queue.ExecuteAsync(() => DatabaseTransaction.Read(database.Path, connection =>
        {
            // Stop at the threshold even when a large backlog is waiting.
            using var failures = DatabaseConnection.Command(connection, """
                SELECT 1 FROM crawl_failures WHERE occurred >= $since LIMIT 1 OFFSET $skip
                """, ("$since", Now - 300_000), ("$skip", options.CrawlFailureThreshold - 1));
            bool crawl = failures.ExecuteScalar() != null;
            token.ThrowIfCancellationRequested();
            using var changes = DatabaseConnection.Command(connection, """
                SELECT 1 FROM index_changes WHERE processed_at IS NULL LIMIT 1 OFFSET $skip
                """, ("$skip", options.IndexLagThreshold - 1));
            return (crawl, changes.ExecuteScalar() != null);
        }, token), token);

    public Task ExpireAsync(CancellationToken token) => queue.ExecuteAsync(() =>
        DatabaseTransaction.Write(database.Path, connection =>
        {
            DatabaseConnection.Execute(connection, """
                DELETE FROM operator_audit WHERE id IN
                (SELECT id FROM operator_audit WHERE occurred < $cutoff LIMIT 500)
                """, ("$cutoff", Cutoff));
            token.ThrowIfCancellationRequested();
            DatabaseConnection.Execute(connection, """
                DELETE FROM operator_alerts WHERE id IN
                (SELECT id FROM operator_alerts WHERE recovered < $cutoff LIMIT 500)
                """, ("$cutoff", Cutoff));
            return true;
        }, token), token);

    public ValueTask DisposeAsync() => queue.DisposeAsync();
}
