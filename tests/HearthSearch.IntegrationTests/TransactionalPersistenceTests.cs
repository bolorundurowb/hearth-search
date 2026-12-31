using HearthSearch.Core.Configuration;
using HearthSearch.Core.Persistence;
using HearthSearch.Infrastructure.Persistence;
using Xunit;

namespace HearthSearch.IntegrationTests;

public sealed class TransactionalPersistenceTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("hearth-persistence-").FullName;
    private string DatabasePath => Path.Combine(directory, "hearth.db");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ImportCanBeReplayedAndUpdatesOnlyNewVersions()
    {
        SchemaMigrator.Migrate(DatabasePath, Token);
        var options = new DatabaseOptions { Path = DatabasePath, BatchSize = 2 };
        await using var storage = new AsyncDocumentStorage(options);
        var importer = new DocumentImporter(storage, options);
        var fixture = Enumerable.Range(1, 5).Select(i =>
            new ImportDocument($"https://example.org/{i}", $"Title {i}", "Body", 1, 100, 100)).ToArray();

        Assert.Equal(new ImportResult(5, 5), await importer.ImportAsync(fixture, Token));
        var first = await storage.FindByUrlAsync(fixture[0].CanonicalUrl, Token);
        Assert.NotNull(first);
        Assert.Equal(new ImportResult(5, 0), await importer.ImportAsync(fixture, Token));
        var updated = fixture[0] with { Version = 2, Body = "Updated" };
        Assert.Equal(new ImportResult(1, 1), await importer.ImportAsync([updated], Token));
        Assert.Equal(new ImportResult(5, 0), await importer.ImportAsync(fixture, Token));
        var current = await storage.FindByUrlAsync(updated.CanonicalUrl, Token);
        Assert.NotNull(current);
        Assert.Equal(first.Id, current.Id);
        Assert.Equal(2, current.Version);
        Assert.NotEqual(first.ContentHash, current.ContentHash);
        Assert.Equal(5, Count("documents"));
        Assert.Equal(6, Count("index_changes"));
    }

    [Fact]
    public async Task FailedBatchRollsBackDocumentsAndOutbox()
    {
        SchemaMigrator.Migrate(DatabasePath, Token);
        await using var storage = new AsyncDocumentStorage(new DatabaseOptions { Path = DatabasePath });
        var first = Document(1);
        var conflicting = Document(2) with { CanonicalUrl = first.CanonicalUrl };
        await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(
            () => storage.UpsertBatchAsync([first, conflicting], Token));
        Assert.Equal(0, Count("documents"));
        Assert.Equal(0, Count("index_changes"));
        Assert.Equal(1, await storage.UpsertBatchAsync([first], Token));
        Assert.Equal(0, await storage.UpsertBatchAsync([first], Token));
    }

    [Fact]
    public async Task ConcurrentWritersAndReadersPreserveDocumentOutboxPairs()
    {
        SchemaMigrator.Migrate(DatabasePath, Token);
        await using var storage = new AsyncDocumentStorage(new DatabaseOptions
        {
            Path = DatabasePath, BatchSize = 10, QueueCapacity = 2
        });
        var batches = Enumerable.Range(0, 20).Select(batch =>
            Enumerable.Range(batch * 10, 10).Select(Document).ToArray()).ToArray();
        var writes = batches.Select(batch => storage.UpsertBatchAsync(batch, Token)).ToArray();
        var reads = batches.Select(batch => storage.FindByUrlAsync(batch[0].CanonicalUrl, Token)).ToArray();
        Assert.Equal(200, (await Task.WhenAll(writes)).Sum());
        await Task.WhenAll(reads);
        Assert.Equal(200, Count("documents"));
        Assert.Equal(200, Count("index_changes"));
        Assert.Equal(0, (await Task.WhenAll(batches.Select(batch => storage.UpsertBatchAsync(batch, Token)))).Sum());
        Assert.Equal(200, Count("index_changes"));
    }

    [Fact]
    public async Task OversizedAndCancelledBatchesAreNotWritten()
    {
        SchemaMigrator.Migrate(DatabasePath, Token);
        await using var storage = new AsyncDocumentStorage(new DatabaseOptions
        {
            Path = DatabasePath, BatchSize = 1, MaximumBatchBytes = 200
        });
        await Assert.ThrowsAsync<ArgumentException>(() => storage.UpsertBatchAsync([Document(1), Document(2)], Token));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.UpsertBatchAsync([Document(1) with { Body = new string('a', 201) }], Token));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => storage.UpsertBatchAsync([Document(1)], cancellation.Token));
        Assert.Equal(0, Count("documents"));
        Assert.Equal(0, Count("index_changes"));
    }

    private static StoredDocument Document(int i) => new($"id-{i}", $"https://example.org/{i}",
        "example.org", "Title", "Body", "hash", 1, 100, 100);

    private long Count(string table)
    {
        using var connection = DatabaseConnection.Open(DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table}";
        return Convert.ToInt64(command.ExecuteScalar());
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
