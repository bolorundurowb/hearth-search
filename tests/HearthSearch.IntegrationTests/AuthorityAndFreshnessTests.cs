using HearthSearch.Api;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Indexing;
using HearthSearch.Core.Persistence;
using HearthSearch.Core.Search;
using HearthSearch.Indexing;
using HearthSearch.Indexing.Lucene;
using HearthSearch.Infrastructure.Persistence;
using HearthSearch.Search;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using OmniAssert;

namespace HearthSearch.IntegrationTests;

public sealed class AuthorityAndFreshnessTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("hearth-authority-");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AuthorityStorageReadsGraphPublishesGenerationAndFeedsIndexOutbox()
    {
        string dbPath = Path.Combine(directory.FullName, "hearth.db");
        SchemaMigrator.Migrate(dbPath, Token);
        var dbOptions = new DatabaseOptions { Path = dbPath };

        await using var docs = new AsyncDocumentStorage(dbOptions);
        await docs.UpsertBatchAsync(
        [
            new StoredDocument("a", "https://example.org/a", "example.org", "Page A", "hearth stove", "ha", 1, 100, 100),
            new StoredDocument("b", "https://example.org/b", "example.org", "Page B", "hearth stove", "hb", 1, 100, 100),
            new StoredDocument("hub", "https://example.org/hub", "example.org", "Hub", "hearth stove", "hh", 1, 100, 100),
        ], Token);

        // Drain initial outbox entries so we can observe authority-triggered reindexing cleanly.
        await using var outbox = new IndexOutbox(dbOptions);
        var initialBatch = await outbox.ReadAsync(Token);
        await outbox.AcknowledgeAsync([.. initialBatch.Changes.Select(change => change.Sequence)], Token);

        using (var connection = DatabaseConnection.Open(dbPath))
        {
            using var insertLinks = connection.CreateCommand();
            insertLinks.CommandText = """
                INSERT INTO links (source_document_id, destination_url, destination_document_id)
                VALUES ('a', 'https://example.org/hub', 'hub'),
                       ('b', 'https://example.org/hub', NULL)
                """;
            insertLinks.ExecuteNonQuery();
        }

        var clock = new FixedTimeProvider(new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero));
        await using var authorityStorage = new AuthorityStorage(dbOptions, clock);
        var worker = new PageRankWorker(
            authorityStorage,
            Options.Create(new IndexingOptions()),
            clock,
            NullLogger<PageRankWorker>.Instance);

        var firstPublication = await worker.RunOnceAsync(Token);
        Ensure.Must((object?)(firstPublication)).NotBeNull();
        Ensure.Must(firstPublication.Generation).Be(1);
        Ensure.Must(firstPublication.PublishedCount).Be(3);
        Ensure.Must(firstPublication.ReindexedCount).Be(3);

        // Running again with no graph changes publishes generation 2 but queues 0 reindex operations.
        var secondPublication = await worker.RunOnceAsync(Token);
        Ensure.Must((object?)(secondPublication)).NotBeNull();
        Ensure.Must(secondPublication.Generation).Be(2);
        Ensure.Must(secondPublication.ReindexedCount).Be(0);
        using (var connection = DatabaseConnection.Open(dbPath))
        using (var generations = connection.CreateCommand())
        {
            generations.CommandText = "SELECT COUNT(*) FROM search_authority WHERE generation < 2";
            Ensure.Must(Convert.ToInt64(generations.ExecuteScalar())).Be(0L);
        }

        // Outbox reads the latest published authority scores for the reindexed documents.
        var reindexBatch = await outbox.ReadAsync(Token);
        var indexedById = reindexBatch.Changes
            .Where(change => !change.Stale && change.Document is not null)
            .ToDictionary(change => change.Id, change => change.Document!);

        Ensure.Must(indexedById.Count).Be(3);
        Ensure.Must(Math.Round(indexedById["hub"].Authority, 6)).Be(Math.Round(1.0, 6));
        Ensure.Must(indexedById["hub"].Authority > indexedById["a"].Authority).BeTrue();
        Ensure.Must(Math.Round(indexedById["b"].Authority, 6)).Be(Math.Round(indexedById["a"].Authority, 6));
    }

    [Fact]
    public async Task SearchReranksCandidatesByAuthorityAndFreshnessWithStableTieBreaking()
    {
        var now = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(now);
        long freshTimestamp = now.ToUnixTimeMilliseconds();
        long staleTimestamp = now.AddDays(-180).ToUnixTimeMilliseconds();

        using var source = new LuceneSearcherSource(new IndexingOptions { Path = Path.Combine(directory.FullName, "index") });
        source.Current.Upsert(new IndexedDocument("low", 1, "https://example.org/low", "Hearth", "Hearth stove", [], "en", staleTimestamp, 0.1, []), Token);
        source.Current.Upsert(new IndexedDocument("fresh", 1, "https://example.org/fresh", "Hearth", "Hearth stove", [], "en", freshTimestamp, 0.1, []), Token);
        // Force a second segment so global document IDs differ from segment-local rows.
        source.Current.Refresh(Token);
        source.Current.Upsert(new IndexedDocument("auth", 1, "https://example.org/auth", "Hearth", "Hearth stove", [], "en", staleTimestamp, 1.0, []), Token);
        source.Current.Upsert(new IndexedDocument("both", 1, "https://example.org/both", "Hearth", "Hearth stove", [], "en", freshTimestamp, 1.0, []), Token);
        source.Current.Refresh(Token);

        var service = new SearchService(source, new SearchOptions(), clock);
        var response = await service.SearchAsync(new SearchRequest("hearth"), Token);

        var ids = response.Results.Cast<WebHit>()
            .Select(hit => Path.GetFileNameWithoutExtension(new Uri(hit.Url).AbsolutePath))
            .ToArray();

        // With identical BM25 scores and default weights (0.70 text, 0.20 authority, 0.10 freshness):
        // both (auth=1, fresh=1) > auth (auth=1, fresh~0) > fresh (auth=0.1, fresh=1) > low (auth=0.1, fresh~0).
        Ensure.Must(ids).BeSequenceEqual(["both", "auth", "fresh", "low"]);
        Ensure.Must(Math.Round(response.Results[0].Score, 6)).Be(Math.Round(1.0, 6));
        Ensure.Must(Math.Round(response.Results[2].Score, 6)).Be(Math.Round(0.82, 6));
    }

    public void Dispose() => directory.Delete(recursive: true);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
