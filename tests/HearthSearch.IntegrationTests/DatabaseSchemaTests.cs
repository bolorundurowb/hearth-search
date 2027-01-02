using HearthSearch.Core.Persistence;
using HearthSearch.Infrastructure.Persistence;
using Xunit;
using OmniAssert;

namespace HearthSearch.IntegrationTests;

public sealed class DatabaseSchemaTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("hearth-schema-").FullName;
    private string DatabasePath => Path.Combine(directory, "hearth.db");

    [Fact]
    public void MigrationIsIdempotentAndCreatesAllTables()
    {
        SchemaMigrator.Migrate(DatabasePath, TestContext.Current.CancellationToken);
        SchemaMigrator.Migrate(DatabasePath, TestContext.Current.CancellationToken);
        using var connection = DatabaseConnection.Open(DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_schema WHERE type = 'table' ORDER BY name";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
            names.Add(reader.GetString(0));

        foreach (string table in new[] { "documents", "crawl_frontier", "crawl_jobs", "links",
            "operator_audit", "operator_alerts", "provider_settings", "search_analytics", "crawl_defaults", "crawl_activity", "crawl_failures", "media", "index_changes", "search_authority", "result_reports", "query_events", "schema_migrations" })
            Ensure.Must(names).Contain(table);
        reader.Close();
        command.CommandText = "SELECT COUNT(*) FROM schema_migrations";
        Ensure.Must(Convert.ToInt64(command.ExecuteScalar())).Be(10L);
    }

    [Fact]
    public void MigrationUpgradesADatabaseCreatedWithOnlyTheInitialSchema()
    {
        SchemaMigrator.Migrate(DatabasePath, TestContext.Current.CancellationToken);
        using (var connection = DatabaseConnection.Open(DatabasePath))
        using (var command = connection.CreateCommand())
        {
            foreach (string statement in new[]
            {
                "ALTER TABLE links DROP COLUMN anchor_text", "DROP TABLE result_reports",
                "DROP TABLE operator_audit", "DROP TABLE operator_alerts",
                "DROP TABLE provider_settings", "DROP TABLE search_analytics",
                "DROP TABLE crawl_defaults",
                "DROP TABLE crawl_failures",
                "DROP TABLE crawl_activity",
                "DELETE FROM schema_migrations WHERE id >= 2",
                "DROP INDEX frontier_host",
                "ALTER TABLE crawl_jobs DROP COLUMN accepted_urls",
                "INSERT INTO crawl_jobs (id, seed_configuration, scope, limits, status) VALUES ('job', '', '', '', 'running')",
                "DROP TABLE index_changes",
                "CREATE TABLE index_changes (id INTEGER PRIMARY KEY AUTOINCREMENT, document_id TEXT NOT NULL, document_version INTEGER NOT NULL, operation TEXT NOT NULL, processed_at INTEGER, UNIQUE (document_id, document_version))",
                "CREATE INDEX index_changes_pending ON index_changes(processed_at, id)",
                "INSERT INTO index_changes VALUES (3, 'a', 1, 'upsert', 100), (7, 'b', 2, 'delete', NULL)",
            })
            {
                command.CommandText = statement;
                command.ExecuteNonQuery();
            }
        }

        SchemaMigrator.Migrate(DatabasePath, TestContext.Current.CancellationToken);

        using var upgraded = DatabaseConnection.Open(DatabasePath);
        using var query = upgraded.CreateCommand();
        query.CommandText = "SELECT accepted_urls FROM crawl_jobs WHERE id = 'job'";
        Ensure.Must(Convert.ToInt64(query.ExecuteScalar())).Be(0L);
        query.CommandText = "INSERT INTO index_changes (document_id, document_version, operation) VALUES ('c', 1, 'upsert')";
        query.ExecuteNonQuery();
        query.CommandText = "SELECT group_concat(id || document_id || document_version || operation || COALESCE(processed_at, '-'), ' ') FROM index_changes";
        Ensure.Must(query.ExecuteScalar()).Be("3a1upsert100 7b2delete- 8c1upsert-");
        query.CommandText = "SELECT COUNT(*) FROM schema_migrations";
        Ensure.Must(Convert.ToInt64(query.ExecuteScalar())).Be(10L);
    }

    [Fact]
    public async Task ReportsSurviveRestartAndSupportResolutionDeletionAndExpiry()
    {
        var token = TestContext.Current.CancellationToken;
        SchemaMigrator.Migrate(DatabasePath, token);
        var options = new HearthSearch.Core.Configuration.DatabaseOptions { Path = DatabasePath };
        await using (var first = new ReportStore(options, TimeProvider.System))
            Ensure.Must(await first.SubmitAsync("https://example.org/", "broken", "Can't load", token)).BeTrue();

        await using var store = new ReportStore(options, TimeProvider.System);
        var report = (await store.ListAsync(token)).RequireSingle();
        Ensure.Must(report.Comment).Be("Can't load");
        await store.ModerateAsync(report.Id, false, token);
        Ensure.Must((await store.ListAsync(token)).RequireSingle().Resolved).BeTrue();
        await store.ModerateAsync(report.Id, true, token);
        Ensure.Must(await store.ListAsync(token)).BeEmpty();
        await store.SubmitAsync("https://example.org/", "unsafe", "", token);
        await using var future = new ReportStore(options, new FutureClock());
        Ensure.Must(await future.ListAsync(token)).BeEmpty();
    }

    private sealed class FutureClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddDays(31);
    }

    [Fact]
    public void MigrationRejectsChangedChecksum()
    {
        SchemaMigrator.Migrate(DatabasePath, TestContext.Current.CancellationToken);
        using (var connection = DatabaseConnection.Open(DatabasePath))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE schema_migrations SET checksum = 'changed'";
            command.ExecuteNonQuery();
        }

        Ensure.Throws<InvalidOperationException>(() => SchemaMigrator.Migrate(DatabasePath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void DocumentUpsertBindsTextAndAtomicallyRecordsNewVersions()
    {
        SchemaMigrator.Migrate(DatabasePath, TestContext.Current.CancellationToken);
        var storage = new DocumentStorage(DatabasePath);
        var document = new StoredDocument("doc", "https://example.org/'", "example.org",
            "Title", "'); DROP TABLE documents; --", "hash", 1, 100, 100);
        Ensure.Must(storage.Upsert(document, TestContext.Current.CancellationToken)).BeTrue();
        Ensure.Must(storage.Upsert(document, TestContext.Current.CancellationToken)).BeFalse();
        var updated = document with { Version = 2, Body = "updated" };
        Ensure.Must(storage.Upsert(updated, TestContext.Current.CancellationToken)).BeTrue();
        Ensure.Must(storage.Upsert(document, TestContext.Current.CancellationToken)).BeFalse();
        Ensure.Must(storage.FindByUrl(document.CanonicalUrl, TestContext.Current.CancellationToken)).Be(updated);
        Ensure.Must((object?)(storage.FindByUrl("' OR 1=1 --", TestContext.Current.CancellationToken))).BeNull();

        using var connection = DatabaseConnection.Open(DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM index_changes";
        Ensure.Must(Convert.ToInt64(command.ExecuteScalar())).Be(2L);
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
