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
        Assert.Equal(0, Hits(index, new MatchAllDocsQuery()));
        index.Refresh(Token);

        index.Search(searcher =>
        {
            Assert.IsType<BM25Similarity>(searcher.Similarity);
            Assert.Equal(1, searcher.Search(new TermQuery(new Term(IndexSchema.Title, "hearth")), 10).TotalHits);
            Assert.Equal(1, searcher.Search(new TermQuery(new Term(IndexSchema.Headings, "heading")), 10).TotalHits);
            Assert.Equal(1, searcher.Search(new TermQuery(new Term(IndexSchema.Body, "searchable")), 10).TotalHits);
            Assert.Equal(1, searcher.Search(new TermQuery(new Term(IndexSchema.Host, "example.org")), 10).TotalHits);
            Assert.Equal(1, searcher.Search(new TermQuery(new Term(IndexSchema.FileExtension, "pdf")), 10).TotalHits);
            Assert.Equal(1, searcher.Search(new TermQuery(new Term(IndexSchema.Language, "en")), 10).TotalHits);
            Assert.Equal(1, searcher.Search(new TermQuery(new Term(IndexSchema.Url, source.CanonicalUrl)), 10).TotalHits);
            Assert.Equal(1, searcher.Search(new TermQuery(new Term(IndexSchema.MediaKind, "image")), 10).TotalHits);
            Assert.Equal(1, searcher.Search(new TermQuery(new Term(IndexSchema.MediaText, "sunrise")), 10).TotalHits);
            Assert.Equal(1, searcher.Search(NumericRangeQuery.NewInt64Range(IndexSchema.DocumentVersion, 1, 1, true, true), 10).TotalHits);
            Assert.Equal(1, searcher.Search(NumericRangeQuery.NewDoubleRange(IndexSchema.Authority, 0.5, 1.0, true, true), 10).TotalHits);
            Assert.Equal(1, searcher.Search(NumericRangeQuery.NewInt64Range(IndexSchema.UpdatedAt, 100, 100, true, true), 10).TotalHits);
            var scoreDoc = Assert.Single(searcher.Search(new MatchAllDocsQuery(), 10).ScoreDocs);
            var stored = IndexSchema.ReadDocument(searcher.Doc(scoreDoc.Doc));
            Assert.Equal(source.Id, stored.Id);
            Assert.Equal(source.Version, stored.Version);
            Assert.Equal(source.Title, stored.Title);
            Assert.Equal(source.Body, stored.Body);
            Assert.Equal(source.Headings, stored.Headings);
            Assert.Equal("en", stored.Language);
            Assert.Equal(source.CanonicalUrl, stored.CanonicalUrl);
            Assert.Equal(source.UpdatedAt, stored.UpdatedAt);
            Assert.Equal(source.Authority, stored.Authority);
            Assert.Equal(source.Media, stored.Media);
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
            Assert.Equal(1, Hits(index, new MatchAllDocsQuery()));
            Assert.Equal(0, Hits(index, new TermQuery(new Term(IndexSchema.Body, "searchable"))));
            Assert.Equal(1, Hits(index, new TermQuery(new Term(IndexSchema.Body, "replacement"))));
            index.Commit(Token);
            index.Upsert(Sample("uncommitted"), Token);
            index.Refresh(Token);
            Assert.Equal(2, Hits(index, new MatchAllDocsQuery()));
        }

        using (var reopened = new LuceneIndex(Options))
        {
            Assert.Equal(1, Hits(reopened, new MatchAllDocsQuery()));
            Assert.Equal(1, Hits(reopened, new TermQuery(new Term(IndexSchema.Body, "replacement"))));
            reopened.Delete("doc", Token);
            reopened.Refresh(Token);
            Assert.Equal(0, Hits(reopened, new MatchAllDocsQuery()));
            reopened.Commit(Token);
        }

        using var final = new LuceneIndex(Options);
        Assert.Equal(0, Hits(final, new MatchAllDocsQuery()));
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
            Assert.Equal(2, Hits(index, new MatchAllDocsQuery()));
        }
        finally
        {
            release.Set();
        }
        Assert.Equal(1, await read);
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

        Assert.Equal(new[] { "a", "b", "c" }, ids);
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

        Assert.Throws<InvalidOperationException>(() => new LuceneIndex(Options));
        using var reopened = FSDirectory.Open(directory);
        Assert.True(DirectoryReader.IndexExists(reopened));
    }

    private static int Hits(LuceneIndex index, Query query) =>
        index.Search(searcher => searcher.Search(query, 10).TotalHits, Token);

    private static IndexedDocument Sample(string id) => new(id, 1, $"https://example.org/{id}.PDF?download=1",
        "Hearth Search", "Searchable body", ["First heading", "Second heading"], "EN", 100, 0.75,
        [new IndexedMedia("image", "https://example.org/sun.png", "Sunrise", "Golden sun", 800, 600)]);

    public void Dispose() => directory.Delete(recursive: true);
}
