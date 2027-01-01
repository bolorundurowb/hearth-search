using System.Data.Common;
using Turso.Data.Sqlite;

namespace HearthSearch.Infrastructure.Persistence;

// Invoke on dedicated database workers. Each attempt owns a fresh connection.
internal static class DatabaseTransaction
{
    internal static T Write<T>(string path, Func<DbConnection, T> operation, CancellationToken cancellationToken) =>
        Retry(() =>
        {
            using var connection = DatabaseConnection.Open(path);
            DatabaseConnection.Execute(connection, "BEGIN CONCURRENT");
            try
            {
                T result = operation(connection);
                cancellationToken.ThrowIfCancellationRequested();
                DatabaseConnection.Execute(connection, "COMMIT");
                return result;
            }
            catch
            {
                // A conflict can have already aborted the transaction. Closing the
                // connection also discards an unfinished transaction.
                try { DatabaseConnection.Execute(connection, "ROLLBACK"); }
                catch (DbException) { }
                throw;
            }
        }, cancellationToken);

    // Beginning and committing a concurrent transaction each flush to disk, even when nothing changed.
    // A plain transaction gives the same consistent snapshot without that cost.
    internal static T Read<T>(string path, Func<DbConnection, T> operation, CancellationToken cancellationToken) =>
        Retry(() =>
        {
            using var connection = DatabaseConnection.Open(path);
            DatabaseConnection.Execute(connection, "BEGIN");
            try { return operation(connection); }
            finally { DatabaseConnection.Execute(connection, "ROLLBACK"); }
        }, cancellationToken);

    internal static T Retry<T>(Func<T> operation, CancellationToken cancellationToken)
    {
        const int maximumRetries = 16;
        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return operation(); }
            catch (SqliteException exception) when (attempt < maximumRetries && IsConflict(exception))
            {
                int backoff = Math.Min(1000, 10 * (1 << Math.Min(attempt, 7)));
                int delay = Random.Shared.Next(backoff / 2, backoff + 1);
                if (cancellationToken.WaitHandle.WaitOne(delay))
                    cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    private static bool IsConflict(SqliteException exception) =>
        exception.Message.Contains("busy", StringComparison.OrdinalIgnoreCase) ||
        exception.Message.Contains("locked", StringComparison.OrdinalIgnoreCase) ||
        exception.Message.Contains("conflict", StringComparison.OrdinalIgnoreCase);
}
