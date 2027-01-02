using HearthSearch.Core.Configuration;
using HearthSearch.Core.Persistence;
using HearthSearch.Infrastructure.Persistence;
using Xunit;
using OmniAssert;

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

        Ensure.Must(await importer.ImportAsync(fixture, Token)).Be(new ImportResult(5, 5));
        var first = await storage.FindByUrlAsync(fixture[0].CanonicalUrl, Token);
        Ensure.Must((object?)(first)).NotBeNull();
        Ensure.Must(await importer.ImportAsync(fixture, Token)).Be(new ImportResult(5, 0));
        var updated = fixture[0] with { Version = 2, Body = "Updated" };
        Ensure.Must(await importer.ImportAsync([updated], Token)).Be(new ImportResult(1, 1));
        Ensure.Must(await importer.ImportAsync(fixture, Token)).Be(new ImportResult(5, 0));
        var current = await storage.FindByUrlAsync(updated.CanonicalUrl, Token);
        Ensure.Must((object?)(current)).NotBeNull();
        Ensure.Must(current.Id).Be(first.Id);
        Ensure.Must(current.Version).Be(2);
        Ensure.Must(!Equals(first.ContentHash, current.ContentHash)).BeTrue();
        Ensure.Must(Count("documents")).Be(5);
        Ensure.Must(Count("index_changes")).Be(6);
    }

    [Fact]
    public async Task FailedBatchRollsBackDocumentsAndOutbox()
    {
        SchemaMigrator.Migrate(DatabasePath, Token);
        await using var storage = new AsyncDocumentStorage(new DatabaseOptions { Path = DatabasePath });
        var first = Document(1);
        var conflicting = Document(2) with { CanonicalUrl = first.CanonicalUrl };
        await Ensure.ThrowsAsync<System.Data.Common.DbException>(() => storage.UpsertBatchAsync([first, conflicting], Token));
        Ensure.Must(Count("documents")).Be(0);
        Ensure.Must(Count("index_changes")).Be(0);
        Ensure.Must(await storage.UpsertBatchAsync([first], Token)).Be(1);
        Ensure.Must(await storage.UpsertBatchAsync([first], Token)).Be(0);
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
        Ensure.Must((await Task.WhenAll(writes)).Sum()).Be(200);
        await Task.WhenAll(reads);
        Ensure.Must(Count("documents")).Be(200);
        Ensure.Must(Count("index_changes")).Be(200);
        Ensure.Must((await Task.WhenAll(batches.Select(batch => storage.UpsertBatchAsync(batch, Token)))).Sum()).Be(0);
        Ensure.Must(Count("index_changes")).Be(200);
    }

    [Fact]
    public async Task OversizedAndCancelledBatchesAreNotWritten()
    {
        SchemaMigrator.Migrate(DatabasePath, Token);
        await using var storage = new AsyncDocumentStorage(new DatabaseOptions
        {
            Path = DatabasePath, BatchSize = 1, MaximumBatchBytes = 200
        });
        await Ensure.ThrowsAsync<ArgumentException>(() => storage.UpsertBatchAsync([Document(1), Document(2)], Token));
        await Ensure.ThrowsAsync<ArgumentException>(() => storage.UpsertBatchAsync([Document(1) with { Body = new string('a', 201) }], Token));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Ensure.ThrowsAsync<OperationCanceledException>(() => storage.UpsertBatchAsync([Document(1)], cancellation.Token));
        Ensure.Must(Count("documents")).Be(0);
        Ensure.Must(Count("index_changes")).Be(0);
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
