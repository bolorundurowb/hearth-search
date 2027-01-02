using HearthSearch.Core.Persistence;
using HearthSearch.Infrastructure.Persistence;
using Xunit;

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
            "crawl_activity", "crawl_failures", "media", "index_changes", "search_authority", "result_reports", "query_events", "schema_migrations" })
            Assert.Contains(table, names);
        reader.Close();
        command.CommandText = "SELECT COUNT(*) FROM schema_migrations";
        Assert.Equal(6L, Convert.ToInt64(command.ExecuteScalar()));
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
        Assert.Equal(0L, Convert.ToInt64(query.ExecuteScalar()));
        query.CommandText = "INSERT INTO index_changes (document_id, document_version, operation) VALUES ('c', 1, 'upsert')";
        query.ExecuteNonQuery();
        query.CommandText = "SELECT group_concat(id || document_id || document_version || operation || COALESCE(processed_at, '-'), ' ') FROM index_changes";
        Assert.Equal("3a1upsert100 7b2delete- 8c1upsert-", query.ExecuteScalar());
        query.CommandText = "SELECT COUNT(*) FROM schema_migrations";
        Assert.Equal(6L, Convert.ToInt64(query.ExecuteScalar()));
    }

    [Fact]
    public async Task ReportsSurviveRestartAndSupportResolutionDeletionAndExpiry()
    {
        var token = TestContext.Current.CancellationToken;
        SchemaMigrator.Migrate(DatabasePath, token);
        var options = new HearthSearch.Core.Configuration.DatabaseOptions { Path = DatabasePath };
        await using (var first = new ReportStore(options, TimeProvider.System))
            Assert.True(await first.SubmitAsync("https://example.org/", "broken", "Can't load", token));

        await using var store = new ReportStore(options, TimeProvider.System);
        var report = Assert.Single(await store.ListAsync(token));
        Assert.Equal("Can't load", report.Comment);
        await store.ModerateAsync(report.Id, false, token);
        Assert.True(Assert.Single(await store.ListAsync(token)).Resolved);
        await store.ModerateAsync(report.Id, true, token);
        Assert.Empty(await store.ListAsync(token));
        await store.SubmitAsync("https://example.org/", "unsafe", "", token);
        await using var future = new ReportStore(options, new FutureClock());
        Assert.Empty(await future.ListAsync(token));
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

        Assert.Throws<InvalidOperationException>(() => SchemaMigrator.Migrate(DatabasePath, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void DocumentUpsertBindsTextAndAtomicallyRecordsNewVersions()
    {
        SchemaMigrator.Migrate(DatabasePath, TestContext.Current.CancellationToken);
        var storage = new DocumentStorage(DatabasePath);
        var document = new StoredDocument("doc", "https://example.org/'", "example.org",
            "Title", "'); DROP TABLE documents; --", "hash", 1, 100, 100);
        Assert.True(storage.Upsert(document, TestContext.Current.CancellationToken));
        Assert.False(storage.Upsert(document, TestContext.Current.CancellationToken));
        var updated = document with { Version = 2, Body = "updated" };
        Assert.True(storage.Upsert(updated, TestContext.Current.CancellationToken));
        Assert.False(storage.Upsert(document, TestContext.Current.CancellationToken));
        Assert.Equal(updated, storage.FindByUrl(document.CanonicalUrl, TestContext.Current.CancellationToken));
        Assert.Null(storage.FindByUrl("' OR 1=1 --", TestContext.Current.CancellationToken));

        using var connection = DatabaseConnection.Open(DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM index_changes";
        Assert.Equal(2L, Convert.ToInt64(command.ExecuteScalar()));
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
