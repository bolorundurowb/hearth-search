using HearthSearch.Core.Configuration;
using HearthSearch.Core.Indexing;
using HearthSearch.Indexing.Lucene;
using Lucene.Net.Analysis.Standard;
using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Search.Similarities;
using Lucene.Net.Store;
using Lucene.Net.Util;
using Xunit;
using OmniAssert;

namespace HearthSearch.IntegrationTests;

public sealed class LuceneIndexTests : IDisposable
{
    private readonly DirectoryInfo directory = System.IO.Directory.CreateTempSubdirectory("hearth-lucene-");
    private IndexingOptions Options => new() { Path = directory.FullName };
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void IndexesTextFiltersRankSignalsAndStoredDisplayData()
    {
        using var index = new LuceneIndex(Options);
        var source = Sample("doc");
        index.Upsert(source, Token);
        Ensure.Must(Hits(index, new MatchAllDocsQuery())).Be(0);
        index.Refresh(Token);

        index.Search(searcher =>
        {
            (searcher.Similarity).RequireType<BM25Similarity>();
            Ensure.Must(searcher.Search(new TermQuery(new Term(IndexSchema.Title, "hearth")), 10).TotalHits).Be(1);
            Ensure.Must(searcher.Search(new TermQuery(new Term(IndexSchema.Headings, "heading")), 10).TotalHits).Be(1);
            Ensure.Must(searcher.Search(new TermQuery(new Term(IndexSchema.Body, "searchable")), 10).TotalHits).Be(1);
            Ensure.Must(searcher.Search(new TermQuery(new Term(IndexSchema.Host, "example.org")), 10).TotalHits).Be(1);
            Ensure.Must(searcher.Search(new TermQuery(new Term(IndexSchema.FileExtension, "pdf")), 10).TotalHits).Be(1);
            Ensure.Must(searcher.Search(new TermQuery(new Term(IndexSchema.Language, "en")), 10).TotalHits).Be(1);
            Ensure.Must(searcher.Search(new TermQuery(new Term(IndexSchema.Url, source.CanonicalUrl)), 10).TotalHits).Be(1);
            Ensure.Must(searcher.Search(new TermQuery(new Term(IndexSchema.MediaKind, "image")), 10).TotalHits).Be(1);
            Ensure.Must(searcher.Search(new TermQuery(new Term(IndexSchema.MediaText, "sunrise")), 10).TotalHits).Be(1);
            Ensure.Must(searcher.Search(NumericRangeQuery.NewInt64Range(IndexSchema.DocumentVersion, 1, 1, true, true), 10).TotalHits).Be(1);
            Ensure.Must(searcher.Search(NumericRangeQuery.NewDoubleRange(IndexSchema.Authority, 0.5, 1.0, true, true), 10).TotalHits).Be(1);
            Ensure.Must(searcher.Search(NumericRangeQuery.NewInt64Range(IndexSchema.UpdatedAt, 100, 100, true, true), 10).TotalHits).Be(1);
            var scoreDoc = (searcher.Search(new MatchAllDocsQuery(), 10).ScoreDocs).RequireSingle();
            var stored = IndexSchema.ReadDocument(searcher.Doc(scoreDoc.Doc));
            Ensure.Must(stored.Id).Be(source.Id);
            Ensure.Must(stored.Version).Be(source.Version);
            Ensure.Must(stored.Title).Be(source.Title);
            Ensure.Must(stored.Body).Be(source.Body);
            Ensure.Must(stored.Headings).BeSequenceEqual(source.Headings);
            Ensure.Must(stored.Language).Be("en");
            Ensure.Must(stored.CanonicalUrl).Be(source.CanonicalUrl);
            Ensure.Must(stored.UpdatedAt).Be(source.UpdatedAt);
            Ensure.Must(stored.Authority).Be(source.Authority);
            Ensure.Must(stored.Media).BeSequenceEqual(source.Media);
            return true;
        }, Token);
    }

    [Fact]
    public void UpdatesAndDeletesAreVisibleAfterRefreshAndDurableAfterCommit()
    {
        using (var index = new LuceneIndex(Options))
        {
            index.Upsert(Sample("doc"), Token);
            index.Commit(Token);
            index.Refresh(Token);
            index.Upsert(Sample("doc") with { Version = 2, Body = "Replacement" }, Token);
            index.Refresh(Token);
            Ensure.Must(Hits(index, new MatchAllDocsQuery())).Be(1);
            Ensure.Must(Hits(index, new TermQuery(new Term(IndexSchema.Body, "searchable")))).Be(0);
            Ensure.Must(Hits(index, new TermQuery(new Term(IndexSchema.Body, "replacement")))).Be(1);
            index.Commit(Token);
            index.Upsert(Sample("uncommitted"), Token);
            index.Refresh(Token);
            Ensure.Must(Hits(index, new MatchAllDocsQuery())).Be(2);
        }

        using (var reopened = new LuceneIndex(Options))
        {
            Ensure.Must(Hits(reopened, new MatchAllDocsQuery())).Be(1);
            Ensure.Must(Hits(reopened, new TermQuery(new Term(IndexSchema.Body, "replacement")))).Be(1);
            reopened.Delete("doc", Token);
            reopened.Refresh(Token);
            Ensure.Must(Hits(reopened, new MatchAllDocsQuery())).Be(0);
            reopened.Commit(Token);
        }

        using var final = new LuceneIndex(Options);
        Ensure.Must(Hits(final, new MatchAllDocsQuery())).Be(0);
    }

    [Fact]
    public async Task ActiveSearcherRetainsItsSnapshotDuringRefresh()
    {
        using var index = new LuceneIndex(Options);
        index.Upsert(Sample("old"), Token);
        index.Refresh(Token);
        using var acquired = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var read = Task.Run(() => index.Search(searcher =>
        {
            acquired.Set();
            release.Wait(Token);
            return searcher.Search(new MatchAllDocsQuery(), 10).TotalHits;
        }, Token), Token);

        try
        {
            acquired.Wait(Token);
            index.Delete("old", Token);
            index.Upsert(Sample("new"), Token);
            index.Upsert(Sample("other"), Token);
            index.Refresh(Token);
            Ensure.Must(Hits(index, new MatchAllDocsQuery())).Be(2);
        }
        finally
        {
            release.Set();
        }
        Ensure.Must(await read).Be(1);
    }

    [Fact]
    public void RankSignalsAndStableIdSupportSorting()
    {
        using var index = new LuceneIndex(Options);
        index.Upsert(Sample("b") with { UpdatedAt = 200, Authority = 0.9 }, Token);
        index.Upsert(Sample("a") with { UpdatedAt = 200, Authority = 0.9 }, Token);
        index.Upsert(Sample("c") with { UpdatedAt = 300, Authority = 0.5 }, Token);
        index.Refresh(Token);
        string[] ids = index.Search(searcher =>
        {
            var sort = new Sort(
                new SortField(IndexSchema.Authority, SortFieldType.DOUBLE, true),
                new SortField(IndexSchema.UpdatedAt, SortFieldType.INT64, true),
                new SortField(IndexSchema.Id, SortFieldType.STRING));
            return searcher.Search(new MatchAllDocsQuery(), 10, sort).ScoreDocs
                .Select(hit => searcher.Doc(hit.Doc).Get(IndexSchema.Id)).ToArray();
        }, Token);

        Ensure.Must(ids).BeSequenceEqual(new[] { "a", "b", "c" });
    }

    [Fact]
    public void RejectsForeignIndexWithoutOverwritingIt()
    {
        using (var disk = FSDirectory.Open(directory))
        using (var analyzer = new StandardAnalyzer(LuceneVersion.LUCENE_48))
        using (var writer = new IndexWriter(disk, new IndexWriterConfig(LuceneVersion.LUCENE_48, analyzer)))
        {
            writer.Commit();
        }

        Ensure.Throws<InvalidOperationException>(() => new LuceneIndex(Options));
        using var reopened = FSDirectory.Open(directory);
        Ensure.Must(DirectoryReader.IndexExists(reopened)).BeTrue();
    }

    private static int Hits(LuceneIndex index, Query query) =>
        index.Search(searcher => searcher.Search(query, 10).TotalHits, Token);

    private static IndexedDocument Sample(string id) => new(id, 1, $"https://example.org/{id}.PDF?download=1",
        "Hearth Search", "Searchable body", ["First heading", "Second heading"], "EN", 100, 0.75,
        [new IndexedMedia("image", "https://example.org/sun.png", "Sunrise", "Golden sun", 800, 600)]);

    public void Dispose() => directory.Delete(recursive: true);
}
