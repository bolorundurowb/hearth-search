using System.Data.Common;
using System.Security.Cryptography;
using System.Text;

namespace HearthSearch.Infrastructure.Persistence;

public static class SchemaMigrator
{
    // Append new migrations. Applied statements are verified by checksum and must not change.
    private static readonly string[][] Migrations =
    [
        InitialSchema.Statements,
        FrontierSchedulingSchema.Statements,
        OutboxSequenceSchema.Statements,
        ["""
        CREATE TABLE result_reports (
            id TEXT PRIMARY KEY, url TEXT NOT NULL, category TEXT NOT NULL, comment TEXT NOT NULL,
            created INTEGER NOT NULL, resolved INTEGER NOT NULL DEFAULT 0
        )
        """],
        CrawlActivitySchema.Statements,
        ["ALTER TABLE links ADD COLUMN anchor_text TEXT"],
        ["""
        CREATE TABLE crawl_defaults (
            id INTEGER PRIMARY KEY CHECK (id = 1), site_pages INTEGER NOT NULL,
            site_depth INTEGER NOT NULL, open_web_pages INTEGER NOT NULL
        )
        """],
        ["""
        CREATE TABLE provider_settings (
            name TEXT PRIMARY KEY, enabled INTEGER NOT NULL, revision TEXT NOT NULL
        )
        """],
        ["""
        CREATE TABLE search_analytics (
            day INTEGER NOT NULL, measure TEXT NOT NULL, value INTEGER NOT NULL, PRIMARY KEY (day, measure)
        )
        """],
        [
            """
            CREATE TABLE operator_audit (
                id TEXT PRIMARY KEY, occurred INTEGER NOT NULL, actor TEXT NOT NULL,
                action TEXT NOT NULL, outcome TEXT NOT NULL
            )
            """,
            "CREATE INDEX audit_time ON operator_audit(occurred)",
            """
            CREATE TABLE operator_alerts (
                id TEXT PRIMARY KEY, kind TEXT NOT NULL, opened INTEGER NOT NULL,
                acknowledged INTEGER, recovered INTEGER
            )
            """,
            "CREATE INDEX alert_state ON operator_alerts(recovered, opened)",
            "CREATE INDEX failures_time ON crawl_failures(occurred)"
        ]
    ];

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

            for (int index = VerifyHistory(connection); index < Migrations.Length; index++)
            {
                foreach (var statement in Migrations[index])
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    DatabaseConnection.Execute(connection, statement);
                }

                DatabaseConnection.Execute(connection,
                    "INSERT INTO schema_migrations VALUES ($id, $checksum, $applied)",
                    ("$id", index + 1), ("$checksum", Checksum(Migrations[index])),
                    ("$applied", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            }

            cancellationToken.ThrowIfCancellationRequested();
            DatabaseConnection.Execute(connection, "COMMIT");
        }
        catch
        {
            DatabaseConnection.Execute(connection, "ROLLBACK");
            throw;
        }
    }

    private static int VerifyHistory(DbConnection connection)
    {
        using var history = DatabaseConnection.Command(connection,
            "SELECT id, checksum FROM schema_migrations ORDER BY id");
        using var reader = history.ExecuteReader();
        int applied = 0;
        while (reader.Read())
        {
            if (applied == Migrations.Length || reader.GetInt64(0) != applied + 1 ||
                reader.GetString(1) != Checksum(Migrations[applied]))
                throw new InvalidOperationException("Migration history does not match the supported schema.");
            applied++;
        }

        return applied;
    }

    private static string Checksum(string[] statements) =>
        Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(string.Join("\n", statements).Replace("\r\n", "\n"))));
}
