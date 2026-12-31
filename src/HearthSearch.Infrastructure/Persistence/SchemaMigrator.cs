using System.Security.Cryptography;
using System.Text;

namespace HearthSearch.Infrastructure.Persistence;

public static class SchemaMigrator
{
    public static void Migrate(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var connection = DatabaseConnection.Open(path);
        using (var journal = DatabaseConnection.Command(connection, "PRAGMA journal_mode=mvcc"))
        {
            if (!string.Equals(Convert.ToString(journal.ExecuteScalar()), "mvcc", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unable to enable MVCC.");
        }

        DatabaseConnection.Execute(connection, "BEGIN");
        try
        {
            DatabaseConnection.Execute(connection, """
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    id INTEGER PRIMARY KEY,
                    checksum TEXT NOT NULL,
                    applied_at INTEGER NOT NULL
                )
                """);
            var checksum = Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(string.Join("\n", InitialSchema.Statements).Replace("\r\n", "\n"))));

            using (var history = DatabaseConnection.Command(connection,
                "SELECT id, checksum FROM schema_migrations ORDER BY id"))
            using (var reader = history.ExecuteReader())
            {
                if (reader.Read())
                {
                    if (reader.GetInt64(0) != 1 || reader.GetString(1) != checksum || reader.Read())
                        throw new InvalidOperationException("Migration history does not match the supported schema.");

                    cancellationToken.ThrowIfCancellationRequested();
                    reader.Close();
                    DatabaseConnection.Execute(connection, "COMMIT");
                    return;
                }
            }

            foreach (var statement in InitialSchema.Statements)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DatabaseConnection.Execute(connection, statement);
            }

            DatabaseConnection.Execute(connection,
                "INSERT INTO schema_migrations VALUES (1, $checksum, $applied)",
                ("$checksum", checksum), ("$applied", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            cancellationToken.ThrowIfCancellationRequested();
            DatabaseConnection.Execute(connection, "COMMIT");
        }
        catch
        {
            DatabaseConnection.Execute(connection, "ROLLBACK");
            throw;
        }
    }
}
