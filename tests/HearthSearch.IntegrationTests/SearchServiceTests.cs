using System.Text.Json;
using HearthSearch.Api;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Indexing;
using HearthSearch.Core.Search;
using HearthSearch.Indexing.Lucene;
using HearthSearch.Search;
using Xunit;
using OmniAssert;

namespace HearthSearch.IntegrationTests;

public sealed class SearchServiceTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("hearth-search-");
    private readonly LuceneSearcherSource source;
    private readonly LuceneIndex index;
    private readonly ManualTimeProvider time = new();

    public SearchServiceTests()
    {
        source = new LuceneSearcherSource(new IndexingOptions { Path = directory.FullName });
        index = source.Current;
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("latest garden", 0.8)]
    [InlineData("garden portal", 0.975)]
    [InlineData("garden guide", 0.95)]
    [InlineData("garden", 0.9)]
    [InlineData("latest garden guide", 0.9)]
    [InlineData("garden -news", 0.9)]
    public async Task IntentWeightsPreserveMissingDateAndCacheSemantics(string query, double expected)
    {
        Add(Page("a", "latest garden guide portal", "garden") with { UpdatedAt = 0, Authority = 1 });
        var service = Service();
        var response = await service.SearchAsync(new SearchRequest(query), Token);
        Ensure.Must(Math.Round(response.Results.Single().Score, 4)).Be(expected);
        time.Advance(TimeSpan.FromMinutes(1));
        var cached = await service.SearchAsync(new SearchRequest("  " + query.ToUpperInvariant()), Token);
        Ensure.Must(cached.Cached).BeTrue();
        Ensure.Must(cached.Results.Single().Score).Be(response.Results.Single().Score);
        var fixedService = Service(new SearchOptions { IntentRankingEnabled = false });
        var baseline = await fixedService.SearchAsync(new SearchRequest(query), Token);
        Ensure.Must(Math.Round(baseline.Results.Single().Score, 4)).Be(0.9);
    }

    [Fact]
    public async Task LatestPrefersFreshContentOverAnUndatedAuthority()
    {
        Add(Page("a", "latest garden", "garden") with { UpdatedAt = 0, Authority = 1 },
            Page("b", "latest garden", "garden") with { UpdatedAt = time.GetUtcNow().ToUnixTimeMilliseconds() });
        var service = Service();
        Ensure.Must(Ids(await service.SearchAsync(new SearchRequest("garden"), Token))).BeSequenceEqual(["a", "b"]);
        Ensure.Must(Ids(await service.SearchAsync(new SearchRequest("latest garden"), Token))).BeSequenceEqual(["b", "a"]);
    }

    [Fact]
    public async Task FiltersBeforeRankingAndSeparatesCachedDateRanges()
    {
        var day = new DateOnly(2026, 1, 2);
        long start = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        Add(Page("a", "Stove", "") with { UpdatedAt = start },
            Page("b", "Stove", "", "https://docs.example.org/b") with { UpdatedAt = start + 86399999 },
            Page("c", "Stove", "") with { UpdatedAt = start + 86400000 },
            Page("d", "Stove", "") with { UpdatedAt = 0 },
            Page("e", "Stove", "") with { UpdatedAt = start, Language = "fr" },
            Page("f", "Stove", "", "https://other.org/f") with { UpdatedAt = start });
        var service = Service();
        var request = new SearchRequest("stove", Language: "en", Filters: new("example.org", day, day));
        Ensure.Must(Ids(await service.SearchAsync(request, Token)).Order()).BeSequenceEqual(["a", "b"]);
        Ensure.Must((await service.SearchAsync(request, Token)).Cached).BeTrue();
        Ensure.Must(Ids(await service.SearchAsync(request with { Filters = new(null, day.AddDays(1), null) }, Token))).BeSequenceEqual(["c"]);
        Ensure.Must(Ids(await service.SearchAsync(request with { Filters = new(null, null, day) }, Token))).NotContain("d");
    }

    [Theory]
    [InlineData("site:example.org stove", "a,b")]
    [InlineData("site:docs.example.org stove", "b")]
    [InlineData("stove -site:docs.example.org", "a,c")]
    [InlineData("stove filetype:pdf", "b")]
    [InlineData("stove -filetype:pdf", "a,c")]
    [InlineData("site:notexample.org site:docs.example.org stove", "b,c")]
    [InlineData("\"cast iron\"", "a")]
    [InlineData("\"iron cast\"", "")]
    [InlineData("stove -\"cast iron\"", "b,c")]
    [InlineData("stove -manual", "a,c")]
    [InlineData("stove kettle", "c")]
    [InlineData("site:example.org", "a,b")]
    [InlineData("-stove", "")]
    [InlineData("+++", "")]
    [InlineData("title:stove* OR [x TO y] \\", "")]
    public async Task AppliesQueryOperators(string query, string expected)
    {
        Add(
            Page("a", "Stove guide", "A cast iron stove for the kitchen", "https://example.org/a"),
            Page("b", "Stove manual", "Iron parts that are not cast", "https://docs.example.org/b.pdf"),
            Page("c", "Stove and kettle", "Boil water", "https://notexample.org/c"));

        var response = await Service().SearchAsync(new SearchRequest(query), Token);

        Ensure.Must(string.Join(',', Ids(response).Order())).Be(expected);
    }

    [Fact]
    public async Task LongQueriesTolerateMissingWordsAndLanguageIsExact()
    {
        Add(
            Page("en", "Clean a chimney", "Sweep the flue"),
            Page("de", "Clean a chimney", "Sweep the flue") with { Language = "de" });

        var response = await Service().SearchAsync(
            new SearchRequest("how do i clean a chimney", Language: "EN"), Token);

        Ensure.Must(response.Results).BeEmpty();
        response = await Service().SearchAsync(new SearchRequest("please clean a chimney", Language: "EN"), Token);
        Ensure.Must(Ids(response)).BeSequenceEqual(["en"]);
    }

    [Fact]
    public async Task PagesAreStableForEqualScoresAndStopAtTheCandidateLimit()
    {
        // Separate refreshes create separate segments, in an order unrelated to the identifiers.
        foreach (int i in Enumerable.Range(0, 30).OrderBy(i => i * 7 % 30))
            Add(Page($"doc-{i:D2}", "Same title", "Same body"));
        var service = Service(new SearchOptions { CandidateCount = 25, PageSize = 10 });

        var pages = new List<SearchResponse>();
        for (int page = 1; page <= 4; page++)
            pages.Add(await service.SearchAsync(new SearchRequest("same", Page: page), Token));

        Ensure.Must(pages.SelectMany(Ids)).BeSequenceEqual(Enumerable.Range(0, 25).Select(i => $"doc-{i:D2}"));
        Ensure.Must(pages).AllSatisfy(page => page.Total == 25);
        Ensure.Must(pages).AllSatisfy(page => page.TotalIsCapped);
        Ensure.Must(pages[3].Results).BeEmpty();
    }

    [Fact]
    public async Task SnippetsEncodeContentAndMarkMatches()
    {
        string filler = string.Concat(Enumerable.Repeat("unrelated words ", 40));
        Add(Page("a", "Page", $"{filler}<script>alert('x')</script> ember & hearth glow 🔥 {filler}"));

        var response = await Service().SearchAsync(new SearchRequest("ember hearth"), Token);

        string snippet = ((response.Results).RequireSingle()).RequireType<WebHit>().Snippet;
        Ensure.Must(snippet).Contain("<mark>ember</mark> &amp; <mark>hearth</mark> glow");
        Ensure.Must(snippet).NotContain("<script");
        Ensure.Must(snippet).StartWith("… ");
        Ensure.Must(snippet).EndWith(" …");
    }

    [Fact]
    public async Task SnippetsHandleLongUnbrokenTextAndTitleOnlyMatches()
    {
        Add(Page("a", "Ember", string.Concat(Enumerable.Repeat("🔥", 30_000))));

        var response = await Service().SearchAsync(new SearchRequest("ember"), Token);

        string snippet = ((response.Results).RequireSingle()).RequireType<WebHit>().Snippet;
        Ensure.Must(snippet.Length).BeInRange(1, 3_000);
        Ensure.Must(snippet).NotContain("\uFFFD");
    }

    [Fact]
    public async Task SpellingCorrectsOnlyUnknownWordsAndKeepsOperators()
    {
        Add(Page("a", "Fireplace", "A fireplace with a mantel"), Page("b", "Fireplaces", "Fireplace tools"));
        var service = Service();

        var misspelled = await service.SearchAsync(new SearchRequest("firplace site:example.org -smoke"), Token);
        var correct = await service.SearchAsync(new SearchRequest("fireplace"), Token);
        var unknown = await service.SearchAsync(new SearchRequest("zzzzzzzz"), Token);

        Ensure.Must(misspelled.DidYouMean).Be("fireplace site:example.org -smoke");
        Ensure.Must((object?)(correct.DidYouMean)).BeNull();
        Ensure.Must((object?)(unknown.DidYouMean)).BeNull();
    }

    [Fact]
    public async Task SafeSearchAlsoFiltersSpellingAndSuggestions()
    {
        Add(Page("a", "Hentai gallery", "Hentai"), Page("b", "Hens", "Keeping hens"));
        var service = Service();

        Ensure.Must((object?)((await service.SearchAsync(new SearchRequest("hentaj"), Token)).DidYouMean)).BeNull();
        Ensure.Must((await service.SearchAsync(new SearchRequest("hentaj", SafeSearch: false), Token)).DidYouMean).Be("hentai");
        Ensure.Must(await service.SuggestAsync(new SuggestionRequest("hen"), Token)).NotContain(suggestion => suggestion.Contains("hentai", StringComparison.OrdinalIgnoreCase));
        Ensure.Must(await service.SuggestAsync(new SuggestionRequest("hen", SafeSearch: false), Token)).Contain("hentai");
    }

    [Fact]
    public async Task AutocompleteCombinesHistoryHeadingsAndVocabulary()
    {
        Add(Page("a", "Chimney sweeping basics", "chimneys need care") with { Headings = ["Old chimney repairs"] });
        var service = Service();
        await service.SearchAsync(new SearchRequest("chimney care", PrivacyScope: "alice"), Token);

        var suggestions = await service.SuggestAsync(new SuggestionRequest("chim", PrivacyScope: "alice"), Token);

        Ensure.Must(suggestions).BeSequenceEqual(["chimney care", "Chimney sweeping basics", "Old chimney repairs", "chimney", "chimneys"]);
        Ensure.Must(await service.SuggestAsync(new SuggestionRequest("clean chim"), Token)).BeSequenceEqual(["clean chimney", "clean chimneys"]);
        Ensure.Must(await service.SuggestAsync(new SuggestionRequest(" "), Token)).BeEmpty();
    }

    [Fact]
    public async Task AutocompleteNeverSharesHistoryBetweenScopes()
    {
        Add(Page("a", "Stove", "private matter"));
        var service = Service();
        await service.SearchAsync(new SearchRequest("private matter", PrivacyScope: "alice"), Token);
        await service.SearchAsync(new SearchRequest("matter private"), Token);

        Ensure.Must(await service.SuggestAsync(new SuggestionRequest("priv", PrivacyScope: "alice"), Token)).Contain("private matter");
        Ensure.Must(await service.SuggestAsync(new SuggestionRequest("priv", PrivacyScope: "bob"), Token)).NotContain("private matter");
        Ensure.Must(await service.SuggestAsync(new SuggestionRequest("priv"), Token)).NotContain("private matter");
        Ensure.Must(await service.SuggestAsync(new SuggestionRequest("matter"), Token)).NotContain("matter private");
    }

    [Fact]
    public async Task MediaSearchReturnsMatchingItemsFirstAndPreservesFields()
    {
        Add(
            Page("a", "Hearth photos", "A page about a hearth") with
            {
                Media =
                [
                    new IndexedMedia("image", "https://example.org/dog.png", AltText: "A dog"),
                    new IndexedMedia("image", "https://example.org/hearth.jpg", "Hearth", "Lit hearth", 800, 600, "https://example.org/small.jpg"),
                    new IndexedMedia("video", "https://example.org/hearth.mp4", "Hearth video", DurationSeconds: 90),
                    new IndexedMedia("image", "javascript:alert(1)", "Hearth"),
                ],
            },
            Page("b", "Other", "Nothing") with { Media = [new IndexedMedia("image", "https://example.org/cat.png", "Cat")] });
        var service = Service();

        var images = await service.SearchAsync(new SearchRequest("hearth", SearchType.Images, Page: 3), Token);
        var videos = await service.SearchAsync(new SearchRequest("hearth", SearchType.Videos), Token);

        Ensure.Must((images.Page, images.PerPage, images.Total)).Be((1, 2, 2));
        var first = (images.Results[0]).RequireType<ImageHit>();
        Ensure.Must(first).Be(new ImageHit("https://example.org/hearth.jpg", "https://example.org/small.jpg", "Lit hearth", 800, 600,
            "https://example.org/a", first.Score, "local"));
        Ensure.Must((images.Results[1]).RequireType<ImageHit>().Thumbnail).Be("https://example.org/dog.png");
        var video = ((videos.Results).RequireSingle()).RequireType<VideoHit>();
        Ensure.Must((video.Title, video.Duration, video.Kind)).Be(("Hearth video", (int?)90, "video"));
        Ensure.Must(JsonSerializer.Serialize(videos)).Contain("\"Src\":\"https://example.org/hearth.mp4\"");
    }

    [Theory]
    [InlineData("hearth -dog", "hearth.jpg,tree.gif")]
    [InlineData("hearth filetype:gif", "tree.gif")]
    [InlineData("hearth -filetype:gif", "dog.png,hearth.jpg")]
    [InlineData("hearth site:other.example", "")]
    public async Task MediaFiltersApplyToItems(string query, string expected)
    {
        Add(Page("a", "Hearth", "Photos") with
        {
            Media =
            [
                new IndexedMedia("image", "https://example.org/dog.png", "Dog"),
                new IndexedMedia("image", "https://example.org/hearth.jpg", "Hearth"),
                new IndexedMedia("image", "https://example.org/tree.gif?size=2", "Tree"),
            ],
        });

        var response = await Service().SearchAsync(new SearchRequest(query, SearchType.Images), Token);

        Ensure.Must(string.Join(',', response.Results.Cast<ImageHit>()
            .Select(hit => Path.GetFileName(new Uri(hit.Src).AbsolutePath)).Order())).Be(expected);
    }

    [Theory]
    [InlineData(SearchType.Web)]
    [InlineData(SearchType.Images)]
    [InlineData(SearchType.Videos)]
    public async Task SafeSearchAppliesToEveryResultType(SearchType type)
    {
        IndexedMedia[] media =
        [
            new("image", "https://example.org/fine.png", "Hearth"), new("video", "https://example.org/fine.mp4", "Hearth"),
        ];
        Add(
            Page("clean", "Hearth", "Warm") with { Media = media },
            Page("text", "Hearth", "Free porn here") with { Media = [media[0] with { Url = "https://example.org/1.png" }, media[1] with { Url = "https://example.org/1.mp4" }] },
            Page("alt", "Hearth", "Warm") with { Media = [media[0] with { Url = "https://example.org/2.png", AltText = "nsfw" }, media[1] with { Url = "https://example.org/2.mp4" }] },
            Page("custom", "Hearth", "Some secret recipe") with { Media = [media[0] with { Url = "https://example.org/3.png" }, media[1] with { Url = "https://example.org/3.mp4" }] },
            Page("host", "Hearth", "Warm", "https://www.blocked.example/") with { Media = [media[0] with { Url = "https://example.org/4.png" }, media[1] with { Url = "https://example.org/4.mp4" }] });
        var service = Service(new SearchOptions
        {
            AdditionalSafeSearchTerms = ["secret recipe"],
            SafeSearchBlockedHosts = ["blocked.example"],
        });

        var safe = await service.SearchAsync(new SearchRequest("hearth", type), Token);
        var unfiltered = await service.SearchAsync(new SearchRequest("hearth", type, SafeSearch: false), Token);

        Ensure.Must(safe.Total).Be(1);
        Ensure.Must(unfiltered.Total).Be(5);
    }

    [Fact]
    public async Task SafeSearchChecksMediaUrls()
    {
        Add(Page("a", "Hearth", "Warm") with
        {
            Media =
            [
                new IndexedMedia("image", "https://example.org/porn/1.png", "Hearth"),
                new IndexedMedia("image", "https://cdn.blocked.example/2.png", "Hearth"),
            ],
        });

        var response = await Service(new SearchOptions { SafeSearchBlockedHosts = ["blocked.example"] })
            .SearchAsync(new SearchRequest("hearth", SearchType.Images), Token);

        Ensure.Must(response.Results).BeEmpty();
    }

    [Fact]
    public async Task CacheReusesEquivalentQueriesUntilTheIndexChangesOrTheEntryExpires()
    {
        Add(Page("a", "Hearth", "Warm"));
        var service = Service();

        Ensure.Must((await service.SearchAsync(new SearchRequest("hearth"), Token)).Cached).BeFalse();
        var cached = await service.SearchAsync(new SearchRequest("  HEARTH "), Token);
        Ensure.Must(cached.Cached).BeTrue();
        Ensure.Must(cached.Query).Be("  HEARTH ");

        index.Refresh(Token);
        Ensure.Must((await service.SearchAsync(new SearchRequest("hearth"), Token)).Cached).BeTrue();

        Add(Page("b", "Hearth", "Hot"));
        var refreshed = await service.SearchAsync(new SearchRequest("hearth"), Token);
        Ensure.Must(refreshed.Cached).BeFalse();
        Ensure.Must(refreshed.Total).Be(2);
        Ensure.Must(refreshed.Generation > cached.Generation).BeTrue();

        time.Advance(new SearchOptions().CacheDuration);
        Ensure.Must((await service.SearchAsync(new SearchRequest("hearth"), Token)).Cached).BeFalse();
    }

    [Fact]
    public async Task DeletionsInvalidateCachedResponses()
    {
        Add(Page("a", "Hearth", "Warm"), Page("b", "Hearth", "Hot"));
        var service = Service();
        await service.SearchAsync(new SearchRequest("hearth"), Token);

        index.Delete("a", Token);
        index.Refresh(Token);

        Ensure.Must(Ids(await service.SearchAsync(new SearchRequest("hearth"), Token))).BeSequenceEqual(["b"]);
    }

    [Fact]
    public async Task CacheSeparatesEveryInputThatChangesTheResponse()
    {
        Add(Page("a", "Hearth", "Warm"));
        var service = Service();
        var request = new SearchRequest("hearth", PrivacyScope: "alice");
        await service.SearchAsync(request, Token);

        foreach (var other in new[]
        {
            request with { PrivacyScope = "bob" },
            request with { PrivacyScope = null },
            request with { SafeSearch = false },
            request with { Page = 2 },
            request with { Language = "en" },
            request with { Type = SearchType.Images },
        })
        {
            Ensure.Must((await service.SearchAsync(other, Token)).Cached).BeFalse();
        }

        Ensure.Must((await service.SearchAsync(request, Token)).Cached).BeTrue();
    }

    [Fact]
    public async Task CacheEvictsTheLeastRecentlyUsedResponse()
    {
        Add(Page("a", "Hearth", "Warm"));
        var service = Service(new SearchOptions { CacheCapacity = 2 });
        foreach (string query in new[] { "one", "two", "one", "three" })
            await service.SearchAsync(new SearchRequest(query), Token);

        Ensure.Must((await service.SearchAsync(new SearchRequest("one"), Token)).Cached).BeTrue();
        Ensure.Must((await service.SearchAsync(new SearchRequest("two"), Token)).Cached).BeFalse();

        var uncached = Service(new SearchOptions { CacheCapacity = 0 });
        await uncached.SearchAsync(new SearchRequest("one"), Token);
        Ensure.Must((await uncached.SearchAsync(new SearchRequest("one"), Token)).Cached).BeFalse();
    }

    [Fact]
    public async Task RejectsRequestsOutsideLimitsAndHonoursCancellation()
    {
        var service = Service();

        await Ensure.ThrowsAsync<ArgumentException>(() => service.SearchAsync(new SearchRequest(" "), Token));
        await Ensure.ThrowsAsync<ArgumentException>(() => service.SearchAsync(new SearchRequest(new string('a', 257)), Token));
        await Ensure.ThrowsAsync<ArgumentException>(() => service.SearchAsync(new SearchRequest("a", Page: 0), Token));
        await Ensure.ThrowsAsync<ArgumentException>(() => service.SearchAsync(new SearchRequest("a", Page: 101), Token));
        await Ensure.ThrowsAsync<ArgumentException>(() => service.SuggestAsync(new SuggestionRequest(new string('a', 257)), Token));
        await Ensure.ThrowsAsync<OperationCanceledException>(() => service.SearchAsync(new SearchRequest("a"), new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task SearchesRemainConsistentWhileTheIndexChanges()
    {
        Add(Page("doc-0", "Hearth", "Warm"));
        var service = Service();
        var writer = Task.Run(() =>
        {
            for (int i = 1; i <= 50; i++)
                Add(Page($"doc-{i}", "Hearth", "Warm"));
        }, Token);

        var generations = new Dictionary<long, int>();
        while (!writer.IsCompleted)
        {
            foreach (var response in await Task.WhenAll(Enumerable.Range(0, 8)
                .Select(_ => service.SearchAsync(new SearchRequest("hearth"), Token))))
            {
                if (generations.TryGetValue(response.Generation, out int total))
                    Ensure.Must(response.Total).Be(total);
                generations[response.Generation] = response.Total;
            }
        }

        await writer;
        Ensure.Must((await service.SearchAsync(new SearchRequest("hearth"), Token)).Total).Be(51);
    }

    [Fact]
    public async Task RankingMeetsRelevanceJudgements()
    {
        Add(
            Page("wood-guide", "Choosing firewood", "Seasoned firewood burns hotter. Oak and ash are good firewood."),
            Page("wood-store", "Storing logs", "Keep firewood dry under a cover.") with { Headings = ["Firewood storage"] },
            Page("wood-mention", "Winter checklist", "Order salt, check the boiler, buy firewood and service the car."),
            Page("chimney-sweep", "How to sweep a chimney", "Sweep a chimney every year to remove soot."),
            Page("chimney-parts", "Parts of a fireplace", "The chimney carries smoke away from the firebox."),
            Page("stove-install", "Install a wood stove", "A wood stove needs a hearth pad and clearances."),
            Page("stove-clean", "Clean stove glass", "Use damp ash to clean the glass of a wood stove."),
            Page("bread", "Hearth bread", "Bake bread on a hot stone."));
        var service = Service();
        // Grades: 3 is an ideal answer, 1 is a passing mention.
        var judgements = new Dictionary<string, Dictionary<string, int>>
        {
            ["firewood"] = new() { ["wood-guide"] = 3, ["wood-store"] = 2, ["wood-mention"] = 1 },
            ["sweep chimney"] = new() { ["chimney-sweep"] = 3 },
            ["chimney"] = new() { ["chimney-sweep"] = 3, ["chimney-parts"] = 1 },
            ["\"wood stove\""] = new() { ["stove-install"] = 3, ["stove-clean"] = 2 },
            ["hearth bread"] = new() { ["bread"] = 3 },
        };

        foreach (var (query, grades) in judgements)
        {
            string[] ranked = Ids(await service.SearchAsync(new SearchRequest(query), Token)).ToArray();
            double gain = ranked.Select((id, rank) => Gain(grades.GetValueOrDefault(id), rank)).Sum();
            double ideal = grades.Values.OrderDescending().Select(Gain).Sum();

            Ensure.Must((double)ranked.Count(grades.ContainsKey) / grades.Count).Be(1.0);
            Ensure.Must(gain / ideal >= 0.95).BeTrue();
        }
    }

    [Fact]
    public async Task QualityRankingCollapsesCopiesAndDiversifiesHostsBeforePaging()
    {
        Add(Page("a", "garden", "first") with { ContentHash = "copy" },
            Page("b", "garden", "second", "https://other.org/b") with { ContentHash = "copy" },
            Page("c", "garden", "third"),
            Page("d", "garden", "fourth", "https://third.org/d"));
        var service = Service(new SearchOptions { PageSize = 2, DomainResultLimit = 1 });
        var first = await service.SearchAsync(new SearchRequest("garden"), Token);
        var second = await service.SearchAsync(new SearchRequest("garden", Page: 2), Token);
        Ensure.Must(Ids(first)).BeSequenceEqual(["a", "d"]);
        Ensure.Must(Ids(second)).BeSequenceEqual(["c"]);
        Ensure.Must(first.Total).Be(3);
    }

    [Fact]
    public async Task IncomingAnchorRetrievesDestinationAndCanBeExcluded()
    {
        Add(Page("a", "Reference", "Details") with { IncomingAnchors = ["garden irrigation"] });
        Ensure.Must(Ids(await Service().SearchAsync(new SearchRequest("garden irrigation"), Token))).BeSequenceEqual(["a"]);
        Ensure.Must(Ids(await Service().SearchAsync(new SearchRequest("reference -irrigation"), Token))).BeEmpty();
    }

    [Fact]
    public async Task NearbyWordsImproveRanking()
    {
        Add(Page("a", "Reference", "garden soil soil soil soil soil soil irrigation"),
            Page("b", "Reference", "garden irrigation soil soil soil soil soil soil"));
        var service = Service(new SearchOptions { ProximityBoost = 1 });
        Ensure.Must(Ids(await service.SearchAsync(new SearchRequest("garden irrigation"), Token)).First()).Be("b");
    }

    [Fact]
    public async Task SimHashCopiesCollapseAfterFiltersAndDistinctContentRemains()
    {
        string body = new string('x', 250);
        Add(Page("a", "garden", body, "https://one.test/a") with { SimHash = 0x123456789abcdef0, ContentHash = "a" },
            Page("b", "garden", body, "https://two.test/b") with { SimHash = 0x123456789abcdef1, ContentHash = "b" },
            Page("c", "garden", body, "https://two.test/c") with { SimHash = 0xfedcba9876543210, ContentHash = "c" });
        var service = Service();
        Ensure.Must(Ids(await service.SearchAsync(new SearchRequest("garden"), Token))).BeSequenceEqual(["a", "c"]);
        Ensure.Must(Ids(await service.SearchAsync(new SearchRequest("garden site:two.test"), Token))).BeSequenceEqual(["b", "c"]);
    }

    [Theory]
    [InlineData("garden irrigation")]
    [InlineData("irrigation garden")]
    [InlineData("garden garden")]
    public async Task ProximityPreservesEligibleResults(string query)
    {
        Add(Page("a", "Reference", "garden irrigation garden"),
            Page("b", "Reference", "garden soil soil soil soil soil irrigation garden"));
        var baseline = await Service(new SearchOptions { ProximityBoost = 0 }).SearchAsync(new SearchRequest(query), Token);
        var boosted = await Service().SearchAsync(new SearchRequest(query), Token);
        Ensure.Must(Ids(boosted).Order()).BeSequenceEqual(Ids(baseline).Order());
    }

    private static double Gain(int grade, int rank) => (Math.Pow(2, grade) - 1) / Math.Log2(rank + 2);

    private static IEnumerable<string> Ids(SearchResponse response) =>
        response.Results.Cast<WebHit>().Select(hit => Path.GetFileNameWithoutExtension(new Uri(hit.Url).AbsolutePath));

    private SearchService Service(SearchOptions? options = null) =>
        new(source, options ?? new SearchOptions(), time);

    private void Add(params IndexedDocument[] documents)
    {
        foreach (var document in documents)
            index.Upsert(document, CancellationToken.None);
        index.Refresh(CancellationToken.None);
    }

    private static IndexedDocument Page(string id, string title, string body, string? url = null) =>
        new(id, 1, url ?? $"https://example.org/{id}", title, body, [], "en", 100, 0, []);

    public void Dispose()
    {
        source.Dispose();
        directory.Delete(recursive: true);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => ticks;

        public void Advance(TimeSpan duration) => ticks += duration.Ticks;
    }
}
