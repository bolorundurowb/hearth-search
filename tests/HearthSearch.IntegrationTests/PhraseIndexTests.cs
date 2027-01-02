using HearthSearch.Api;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Indexing;
using HearthSearch.Core.Search;
using HearthSearch.Search;
using Xunit;
using OmniAssert;

namespace HearthSearch.IntegrationTests;

public sealed class PhraseIndexTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("hearth-phrases-");
    private readonly LuceneSearcherSource source;

    public PhraseIndexTests() =>
        source = new LuceneSearcherSource(new IndexingOptions { Path = directory.FullName });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void LongerContextRanksFirstAndUnseenContextFallsBackToTheLastWord()
    {
        var index = Count(["clean wood stove", "clean wood stove", "old wood fire", "old wood fire", "new wood fire"]);

        Ensure.Must(Words(index, ["clean", "wood"])).BeSequenceEqual(["stove", "fire"]);
        Ensure.Must(Words(index, ["old", "wood"])).BeSequenceEqual(["fire", "stove"]);
        Ensure.Must(Words(index, ["unseen", "wood"])).BeSequenceEqual(["fire", "stove"]);
        Ensure.Must(Words(index, ["wood"])).BeSequenceEqual(["fire", "stove"]);
        Ensure.Must(Words(index, ["clean", "wood"], "f")).BeSequenceEqual(["fire"]);
        Ensure.Must(Words(index, ["wood", "unseen"])).BeEmpty();
        Ensure.Must(Words(index, [])).BeEmpty();
    }

    [Fact]
    public void PagesAreCountedOnceAndSinglePagePhrasesAreIgnored()
    {
        var index = Count(["wood pile wood pile wood pile", "wood pile", "wood fire", "wood fire", "wood fire", "wood smoke"]);

        Ensure.Must(index.Next(["wood"], "").Select(next => (next.Word, next.Pages)))
            .BeSequenceEqual([("fire", 3), ("pile", 2)]);
    }

    [Theory]
    [InlineData("oak. Fire")]
    [InlineData("oak, fire")]
    [InlineData("oak (fire)")]
    public void PunctuationEndsAPhrase(string text) =>
        Ensure.Must(Words(Count([text, text]), ["oak"])).BeEmpty();

    [Fact]
    public void MemoryLimitsKeepTheMostFrequentPhrases()
    {
        var counter = new PhraseCounter(source.Analyzer, maximumEntries: 1, maximumCounts: 50);
        for (int i = 0; i < 400; i++)
            counter.AddPage([$"wood stove", $"rare{i} phrase{i}", i % 2 == 0 ? "wood fire" : "wood pile"]);

        var index = counter.ToIndex();
        Ensure.Must(index.Count).Be(1);
        Ensure.Must(Words(index, ["wood"])).BeSequenceEqual(["stove"]);
    }

    [Fact]
    public void BuildReadsEveryLivePageOnceUpToTheLimit()
    {
        // More pages than one batch, spread over several segments.
        for (int i = 0; i < 450; i++)
        {
            Upsert(Page($"page-{i:D3}", "wood stove"));
            if (i % 150 == 0)
                source.Current.Refresh(Token);
        }

        source.Current.Refresh(Token);
        source.Current.Delete("page-007", Token);
        source.Current.Delete("page-449", Token);
        source.Current.Refresh(Token);

        Ensure.Must(PhraseIndex.Build(source, 20_000).Index.Next(["wood"], "").Single().Pages).Be(448);
        Ensure.Must(PhraseIndex.Build(source, 250).Index.Next(["wood"], "").Single().Pages).Be(250);
    }

    [Fact]
    public async Task SuggestsTheNextWordAfterATrailingSpaceOrPartialWord()
    {
        Add("a", "wood stove"); Add("b", "wood stove"); Add("c", "wood stain"); Add("d", "wood stain");
        Add("e", "wood stain"); Add("f", "stable stable stable"); Add("g", "stable");
        var service = await ReadyAsync("wood ", "wood stain");

        Ensure.Must(await Suggest(service, "wood ")).BeSequenceEqual(["wood stain", "wood stove"]);
        // Words that follow the context come before more general completions.
        Ensure.Must((await Suggest(service, "Wood st")).Take(3)).BeSequenceEqual(["Wood stain", "Wood stove", "Wood stable"]);
        Ensure.Must(await Suggest(service, "how to clean wood sto")).BeSequenceEqual(["how to clean wood stove"]);
        Ensure.Must(await Suggest(service, "stain ")).BeEmpty();
    }

    [Theory]
    [InlineData("site:example.org wood ", "site:example.org wood stove")]
    [InlineData("\"wood ", "\"wood stove")]
    [InlineData("-smoke wood ", "-smoke wood stove")]
    [InlineData("wood site:", null)]
    [InlineData("wood site:example.org ", null)]
    [InlineData("-wood ", null)]
    [InlineData("-\"wood ", null)]
    [InlineData("\"wood\" ", null)]
    [InlineData("wood -", null)]
    [InlineData("wood \"", null)]
    public async Task OperatorsAndExclusionsAreNotPhraseContext(string query, string? expected)
    {
        Add("a", "wood stove"); Add("b", "wood stove");
        var service = await ReadyAsync("wood ", "wood stove");

        Ensure.Must(await Suggest(service, query)).BeSequenceEqual(expected is null ? [] : [expected]);
    }

    [Fact]
    public async Task SafeSearchHidesWordsAndPhrasesFoundOnlyOnBlockedPages()
    {
        Add("a", "wood hentai"); Add("b", "wood hentai");
        Add("c", "wood panel. nsfw"); Add("d", "wood panel. nsfw");
        Add("e", "wood stove"); Add("f", "wood stove");
        var service = await ReadyAsync("wood ", "wood stove");

        Ensure.Must(await Suggest(service, "wood ")).BeSequenceEqual(["wood stove"]);
        Ensure.Must(await service.SuggestAsync(new SuggestionRequest("wood ", SafeSearch: false), Token))
            .BeSequenceEqual(["wood hentai", "wood panel", "wood stove"]);

        // One permitted page is enough.
        Add("g", "wood panel");
        Ensure.Must(await Suggest(service, "wood ")).Contain("wood panel");
    }

    [Fact]
    public async Task DeletedPagesStopContributingAtTheNextRefresh()
    {
        Add("a", "wood stove"); Add("b", "wood stove"); Add("c", "wood fire"); Add("d", "wood fire");
        var service = await ReadyAsync("wood ", "wood stove");

        source.Current.Delete("a", Token);
        source.Current.Delete("b", Token);
        source.Current.Refresh(Token);

        Ensure.Must(await Suggest(service, "wood ")).BeSequenceEqual(["wood fire"]);
    }

    [Fact]
    public async Task QueriesNeverChangePhraseCounts()
    {
        Add("a", "wood stove"); Add("b", "wood stove"); Add("c", "private matter");
        var service = await ReadyAsync("wood ", "wood stove");
        for (int i = 0; i < 5; i++)
            await service.SearchAsync(new SearchRequest("wood private", PrivacyScope: $"user-{i}"), Token);
        Add("d", "unrelated");
        await Task.Delay(50, Token);

        Ensure.Must(await Suggest(service, "wood ")).BeSequenceEqual(["wood stove"]);
        Ensure.Must(PhraseIndex.Build(source, 100).Index.Next(["wood"], "").Select(next => next.Word)).BeSequenceEqual(["stove"]);
    }

    [Fact]
    public async Task TitlesLeaveRoomForNextWords()
    {
        for (int i = 0; i < 12; i++)
            Upsert(Page($"title-{i:D2}", "Reference") with { Title = $"Wood guide {i}" });
        Add("a", "wood stove"); Add("b", "wood stove");
        var service = await ReadyAsync("wood ", "wood stove");

        var suggestions = await Suggest(service, "wood ");
        Ensure.Must(suggestions.Count).Be(8);
        Ensure.Must(suggestions.Count(text => text.StartsWith("Wood guide", StringComparison.Ordinal))).Be(6);
        Ensure.Must(suggestions.Skip(6)).BeSequenceEqual(["wood guide", "wood stove"]);
    }

    [Fact]
    public async Task ZeroPageLimitDisablesNextWords()
    {
        Add("a", "wood stove"); Add("b", "wood stove");
        var service = new SearchService(source, new SearchOptions { SuggestionPageLimit = 0 }, TimeProvider.System);

        await Suggest(service, "wood ");
        await Task.Delay(100, Token);
        Ensure.Must(await Suggest(service, "wood ")).BeEmpty();
    }

    private PhraseIndex Count(string[] pages)
    {
        var counter = new PhraseCounter(source.Analyzer);
        foreach (string page in pages)
            counter.AddPage([page]);
        return counter.ToIndex();
    }

    private static IEnumerable<string> Words(PhraseIndex index, string[] context, string start = "") =>
        index.Next(context, start).Select(next => next.Word);

    private static Task<IReadOnlyList<string>> Suggest(SearchService service, string query) =>
        service.SuggestAsync(new SuggestionRequest(query), Token);

    // Nothing else suggests a next word, so its appearance shows that the first build has finished.
    private async Task<SearchService> ReadyAsync(string query, string expected)
    {
        var service = new SearchService(source, new SearchOptions(), TimeProvider.System);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!(await Suggest(service, query)).Contains(expected))
        {
            Ensure.Must(DateTime.UtcNow < deadline).BeTrue();
            await Task.Delay(10, Token);
        }

        // The vocabulary index builds separately. A correction shows that it is ready too.
        string misspelt = expected.Split(' ')[^1] is var word ? $"{word[0]}{word[2]}{word[1]}{word[3..]}" : "";
        while (!(await Suggest(service, misspelt)).Contains(word))
        {
            Ensure.Must(DateTime.UtcNow < deadline).BeTrue();
            await Task.Delay(10, Token);
        }

        return service;
    }

    private void Add(string id, string body)
    {
        Upsert(Page(id, body));
        source.Current.Refresh(Token);
    }

    private void Upsert(IndexedDocument document) => source.Current.Upsert(document, Token);

    private static IndexedDocument Page(string id, string body) =>
        new(id, 1, $"https://example.org/{id}", "", body, [], "en", 100, 0, []);

    public void Dispose()
    {
        source.Dispose();
        directory.Delete(recursive: true);
    }
}
