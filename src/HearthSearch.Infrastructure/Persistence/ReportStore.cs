using System.Data.Common;
using HearthSearch.Core.Configuration;

namespace HearthSearch.Infrastructure.Persistence;

public sealed record ResultReport(string Id, string Url, string Category, string Comment, long Created, bool Resolved);

public sealed class ReportStore(DatabaseOptions options, TimeProvider clock) : IAsyncDisposable
{
    private readonly DatabaseWorkerQueue queue = new(1, options.QueueCapacity);

    private Task<T> Run<T>(Func<DbConnection, T> action, CancellationToken token) =>
        queue.ExecuteAsync(() => DatabaseTransaction.Write(options.Path, connection =>
        {
            DatabaseConnection.Execute(connection, "DELETE FROM result_reports WHERE created <= $cutoff",
                ("$cutoff", clock.GetUtcNow().AddDays(-30).ToUnixTimeMilliseconds()));
            token.ThrowIfCancellationRequested();
            return action(connection);
        }, token), token);

    public Task PurgeAsync(CancellationToken token) => Run(_ => true, token);

    public Task<bool> SubmitAsync(string url, string category, string comment, CancellationToken token) =>
        Run(connection =>
        {
            using var count = DatabaseConnection.Command(connection, "SELECT COUNT(*) FROM result_reports");
            if (Convert.ToInt64(count.ExecuteScalar()) >= 200) return false;
            token.ThrowIfCancellationRequested();
            DatabaseConnection.Execute(connection, """
                INSERT INTO result_reports(id, url, category, comment, created)
                VALUES ($id, $url, $category, $comment, $created)
                """, ("$id", Guid.NewGuid().ToString("N")), ("$url", url), ("$category", category),
                ("$comment", comment), ("$created", clock.GetUtcNow().ToUnixTimeMilliseconds()));
            return true;
        }, token);

    public Task<List<ResultReport>> ListAsync(CancellationToken token) => Run(connection =>
    {
        using var command = DatabaseConnection.Command(connection,
            "SELECT id, url, category, comment, created, resolved FROM result_reports ORDER BY resolved, created DESC LIMIT 200");
        using var reader = command.ExecuteReader();
        var reports = new List<ResultReport>();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            reports.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetInt64(4), reader.GetInt64(5) != 0));
        }
        return reports;
    }, token);

    public Task ModerateAsync(string id, bool delete, CancellationToken token) => Run(connection =>
    {
        DatabaseConnection.Execute(connection, delete ? "DELETE FROM result_reports WHERE id = $id" :
            "UPDATE result_reports SET resolved = 1 WHERE id = $id", ("$id", id));
        return true;
    }, token);

    public ValueTask DisposeAsync() => queue.DisposeAsync();
}
