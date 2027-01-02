using HearthSearch.Api;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Indexing;
using HearthSearch.Core.Search;
using HearthSearch.Search;
using Xunit;
using OmniAssert;

namespace HearthSearch.IntegrationTests;

public sealed class SuggestionIndexTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("hearth-suggestions-");
    private readonly LuceneSearcherSource source;

    public SuggestionIndexTests() =>
        source = new LuceneSearcherSource(new IndexingOptions { Path = directory.FullName });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void CompletionsMatchAnExhaustiveRanking()
    {
        var terms = RandomTerms(3_000);
        var index = SuggestionIndex.Build(terms, Token);

        foreach (string prefix in terms.Take(300).SelectMany(term => new[] { term.Term[..1], term.Term[..2], term.Term }).Append("zzz"))
        {
            var expected = Rank(terms.Where(term => term.Term.StartsWith(prefix, StringComparison.Ordinal))).Take(8);
            Ensure.Must(index.Complete(prefix, 8)).BeSequenceEqual(expected);
        }
    }

    [Fact]
    public void FuzzyCompletionsMatchAnExhaustiveRanking()
    {
        var terms = RandomTerms(1_500);
        var index = SuggestionIndex.Build(terms, Token);

        foreach (string prefix in terms.Where(term => term.Term.Length >= 4).Take(150).Select(term => term.Term))
        {
            var expected = Rank(terms.Where(term => StartsWithinOneEdit(term.Term, prefix))).Take(8);
            Ensure.Must(index.CompleteFuzzy(prefix, 8)).BeSequenceEqual(expected);
        }
    }

    [Theory]
    [InlineData("chmney")] // missing letter
    [InlineData("chimmney")] // extra letter
    [InlineData("chimnay")] // wrong letter
    [InlineData("chinmey")] // swapped letters
    [InlineData("chmi")]
    public void OneEditInThePrefixIsTolerated(string prefix) =>
        Ensure.Must(SuggestionIndex.Build([new("chimney", 5), new("garden", 50)], Token).CompleteFuzzy(prefix, 8))
            .BeSequenceEqual([new WeightedTerm("chimney", 5)]);

    [Theory]
    [InlineData("himney")] // the first letter must be correct
    [InlineData("chmnye")] // two edits
    [InlineData("chm")] // too short
    [InlineData("chix")] // the last typed letter must be used
    public void OtherPrefixesAreNotCorrected(string prefix) =>
        Ensure.Must(SuggestionIndex.Build([new("chimney", 5)], Token).CompleteFuzzy(prefix, 8)).BeEmpty();

    [Fact]
    public void EmptyAndNonAsciiVocabulariesAreSupported()
    {
        var empty = SuggestionIndex.Build([], Token);
        Ensure.Must(empty.Complete("a", 8)).BeEmpty();
        Ensure.Must(empty.CompleteFuzzy("abcd", 8)).BeEmpty();

        var index = SuggestionIndex.Build([new("éclair", 1), new("école", 3), new("𝒳ray", 2), new("\uFB01re", 4)], Token);
        Ensure.Must(index.Complete("éc", 8).Select(term => term.Term)).BeSequenceEqual(["école", "éclair"]);
        Ensure.Must(index.Complete("𝒳", 8).Select(term => term.Term)).BeSequenceEqual(["𝒳ray"]);
        Ensure.Must(index.CompleteFuzzy("écloe", 8).Select(term => term.Term)).BeSequenceEqual(["école"]);
    }

    [Fact]
    public void VocabularyLimitKeepsTheMostFrequentWords()
    {
        Add(Page("a", "common", "common rare"), Page("b", "common", "usual"), Page("c", "usual", ""));

        var index = source.Search((searcher, _) => SuggestionIndex.Build(
            searcher.IndexReader, [IndexFields.Title, IndexFields.Body], 2, Token), Token);

        Ensure.Must(index.Count).Be(2);
        Ensure.Must(index.Complete("", 8)).BeSequenceEqual([new WeightedTerm("common", 3), new WeightedTerm("usual", 2)]);
    }

    [Fact]
    public async Task PopularWordLateInAlphabeticalOrderIsSuggestedFirst()
    {
        // More than 500 words precede the popular one, which hides it from an alphabetical scan.
        string rare = string.Join(' ', Enumerable.Range(0, 700).Select(i => $"sta{(char)('a' + i / 26)}{(char)('a' + i % 26)}"));
        Add(Page("a", "Reference", rare), Page("b", "Reference", "stazzle"), Page("c", "Reference", "stazzle"));
        var service = Service();

        await EventuallyAsync(async () => (await service.SuggestAsync(new SuggestionRequest("sta"), Token)) is ["stazzle", ..]);

        var suggestions = await service.SuggestAsync(new SuggestionRequest("old sta"), Token);
        Ensure.Must(suggestions.Count).Be(8);
        Ensure.Must(suggestions[0]).Be("old stazzle");
        Ensure.Must(suggestions.Distinct().Count()).Be(8);
    }

    [Fact]
    public async Task MisspeltPrefixIsCorrectedOnlyTowardsMuchMoreFrequentWords()
    {
        Add([.. Enumerable.Range(0, 30).Select(i => Page($"receive-{i}", "Reference", i < 20 ? "receive" : "stone")),
            Page("typo", "Reference", "recieve"), .. Enumerable.Range(0, 5).Select(i => Page($"stove-{i}", "Reference", "stove"))]);
        var service = Service();

        await EventuallyAsync(async () => (await service.SuggestAsync(new SuggestionRequest("how to reciev"), Token))
            .SequenceEqual(["how to recieve", "how to receive"]));
        Ensure.Must(await service.SuggestAsync(new SuggestionRequest("stov"), Token)).BeSequenceEqual(["stove"]);
        Ensure.Must(await service.SuggestAsync(new SuggestionRequest("site:reciev"), Token)).BeEmpty();
    }

    [Fact]
    public async Task SafeSearchRejectionsDoNotReduceTheNumberOfSuggestions()
    {
        // The blocked words are more frequent than every permitted word.
        string[] blocked = [.. Enumerable.Range(0, 100).Select(i => $"bada{(char)('a' + i / 26)}{(char)('a' + i % 26)}")];
        Add(Page("a", "Reference", string.Join(' ', blocked)), Page("b", "Reference", string.Join(' ', blocked)),
            Page("c", "Reference", "badge badger badges badly badminton badland baddest badness badinage"));
        var service = Service(new SearchOptions { AdditionalSafeSearchTerms = blocked });

        // Only the suggestion index corrects mistakes, so this waits until it has replaced the initial scan.
        await EventuallyAsync(async () =>
            (await service.SuggestAsync(new SuggestionRequest("bdaaa", SafeSearch: false), Token)).Contains("badaaa"));
        Ensure.Must((await service.SuggestAsync(new SuggestionRequest("bad", SafeSearch: false), Token)).All(blocked.Contains)).BeTrue();

        var safe = await service.SuggestAsync(new SuggestionRequest("bad"), Token);
        Ensure.Must(safe.Count).Be(8);
        Ensure.Must(safe.Any(blocked.Contains)).BeFalse();
        // A correction is filtered in the same way as an exact completion.
        Ensure.Must(await service.SuggestAsync(new SuggestionRequest("bdaaa"), Token)).BeEmpty();
    }

    [Fact]
    public async Task SuggestionsFollowAddedAndDeletedPages()
    {
        Add(Page("a", "Reference", "kettle"), Page("keep", "Reference", "unrelated"));
        var service = Service();
        await EventuallyAsync(async () => (await service.SuggestAsync(new SuggestionRequest("kettel"), Token)) is ["kettle"]);

        Add(Page("b", "Reference", "kestrel"));
        await EventuallyAsync(async () =>
            (await service.SuggestAsync(new SuggestionRequest("ke"), Token)).SequenceEqual(["kestrel", "kettle"]));

        // A deleted page takes effect at once, without waiting for the next build.
        source.Current.Delete("a", Token);
        source.Current.Refresh(Token);
        Ensure.Must(await service.SuggestAsync(new SuggestionRequest("ke"), Token)).BeSequenceEqual(["kestrel"]);
    }

    [Fact]
    public async Task SuggestionIndexNeverContainsQueries()
    {
        Add(Page("a", "Reference", "private matter"));
        var service = Service();
        await service.SearchAsync(new SearchRequest("matter private", PrivacyScope: "alice"), Token);
        await EventuallyAsync(async () => (await service.SuggestAsync(new SuggestionRequest("mattre"), Token)) is ["matter"]);

        Ensure.Must(await service.SuggestAsync(new SuggestionRequest("matt", PrivacyScope: "alice"), Token))
            .BeSequenceEqual(["matter private", "matter"]);
        Ensure.Must(await service.SuggestAsync(new SuggestionRequest("matt", PrivacyScope: "bob"), Token)).BeSequenceEqual(["matter"]);
        Ensure.Must(await service.SuggestAsync(new SuggestionRequest("matt"), Token)).BeSequenceEqual(["matter"]);
    }

    private static IEnumerable<WeightedTerm> Rank(IEnumerable<WeightedTerm> terms) =>
        terms.OrderByDescending(term => term.Weight).ThenBy(term => term.Term, StringComparer.Ordinal);

    // A small alphabet makes shared prefixes, near misses and equal weights common.
    private static WeightedTerm[] RandomTerms(int count)
    {
        var random = new Random(7);
        return Enumerable.Range(0, count)
            .Select(_ => string.Concat(Enumerable.Range(0, random.Next(2, 9)).Select(_ => (char)('a' + random.Next(5)))))
            .Distinct()
            .Select(term => new WeightedTerm(term, random.Next(1, 50)))
            .ToArray();
    }

    private static bool StartsWithinOneEdit(string term, string typed)
    {
        if (term[0] != typed[0])
            return false;
        for (int length = 2; length <= term.Length; length++)
        {
            string start = term[..length];
            bool usesLastLetter = start[^1] == typed[^1] || start[^1] == typed[^2] && start[^2] == typed[^1];
            if (usesLastLetter && (start == typed || Edits(typed).Contains(start)))
                return true;
        }

        return false;
    }

    private static HashSet<string> Edits(string word)
    {
        var edits = new HashSet<string>();
        for (int i = 0; i <= word.Length; i++)
        {
            for (char letter = 'a'; letter <= 'e'; letter++)
            {
                edits.Add(word.Insert(i, letter.ToString()));
                if (i < word.Length)
                    edits.Add(word[..i] + letter + word[(i + 1)..]);
            }

            if (i < word.Length)
                edits.Add(word.Remove(i, 1));
            if (i + 1 < word.Length)
                edits.Add(word[..i] + word[i + 1] + word[i] + word[(i + 2)..]);
        }

        return edits;
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!await condition())
        {
            Ensure.Must(DateTime.UtcNow < deadline).BeTrue();
            await Task.Delay(10, Token);
        }
    }

    private SearchService Service(SearchOptions? options = null) =>
        new(source, options ?? new SearchOptions(), TimeProvider.System);

    private void Add(params IndexedDocument[] documents)
    {
        foreach (var document in documents)
            source.Current.Upsert(document, Token);
        source.Current.Refresh(Token);
    }

    private static IndexedDocument Page(string id, string title, string body) =>
        new(id, 1, $"https://example.org/{id}", title, body, [], "en", 100, 0, []);

    public void Dispose()
    {
        source.Dispose();
        directory.Delete(recursive: true);
    }
}
