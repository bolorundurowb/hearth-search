using HearthSearch.Core.Indexing;
using Lucene.Net.Analysis;
using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Util;

namespace HearthSearch.Search;

internal sealed class AutocompleteProvider(Analyzer analyzer, SafeSearchPolicy safeSearch)
{
    public const int MaximumSuggestions = 8;
    private const int MaximumTitleDocuments = 20;
    private const int MaximumTitleLength = 100;
    private const int MaximumVocabularyCandidates = 1024;
    private const int CorrectionFrequencyRatio = 10;

    private static readonly string[] TitleFields = [IndexFields.Title, IndexFields.Headings];
    internal static readonly string[] VocabularyFields = [.. TitleFields, IndexFields.Body];
    private static readonly HashSet<string> LoadedFields = [.. TitleFields];

    public IReadOnlyList<string> Suggest(
        IndexSearcher searcher, SuggestionIndex? index, string prefix, IReadOnlyList<string> history, bool safe,
        CancellationToken cancellationToken)
    {
        var suggestions = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { prefix.Trim() };
        AddAll(history);
        if (suggestions.Count < MaximumSuggestions)
            AddAll(TitlesAndHeadings(searcher, prefix, safe));
        cancellationToken.ThrowIfCancellationRequested();
        if (suggestions.Count < MaximumSuggestions)
            AddAll(VocabularyCompletions(searcher.IndexReader, index, prefix));
        return suggestions;

        void AddAll(IEnumerable<string> candidates)
        {
            foreach (string candidate in candidates)
            {
                if (suggestions.Count == MaximumSuggestions)
                    return;
                if ((!safe || safeSearch.Allows(candidate)) && seen.Add(candidate))
                    suggestions.Add(candidate);
            }
        }
    }

    private IEnumerable<string> TitlesAndHeadings(IndexSearcher searcher, string prefix, bool safe)
    {
        string[] terms = TextAnalysis.Terms(analyzer, prefix);
        if (terms.Length == 0)
            return [];

        var query = new BooleanQuery();
        for (int i = 0; i < terms.Length; i++)
        {
            bool incomplete = i == terms.Length - 1 && !char.IsWhiteSpace(prefix[^1]);
            var fields = new BooleanQuery();
            foreach (string field in TitleFields)
            {
                var term = new Term(field, terms[i]);
                fields.Add(incomplete ? new PrefixQuery(term) : new TermQuery(term), Occur.SHOULD);
            }

            query.Add(fields, Occur.MUST);
        }

        if (safe)
            safeSearch.AddExclusions(query);

        string text = prefix.Trim();
        return searcher.Search(query, null, MaximumTitleDocuments, SearchService.StableOrder).ScoreDocs
            .Select(hit => searcher.Doc(hit.Doc, LoadedFields))
            .SelectMany(document => document.GetValues(IndexFields.Title).Concat(document.GetValues(IndexFields.Headings)))
            .Where(candidate => candidate.Length <= MaximumTitleLength)
            .Select(candidate => (Text: candidate, Position: WordPosition(candidate, text)))
            .Where(candidate => candidate.Position >= 0)
            .OrderBy(candidate => candidate.Position == 0 ? 0 : 1)
            .Select(candidate => candidate.Text)
            .ToArray();
    }

    private IEnumerable<string> VocabularyCompletions(IndexReader reader, SuggestionIndex? index, string prefix)
    {
        int wordStart = prefix.Length;
        while (wordStart > 0 && char.IsLetterOrDigit(prefix[wordStart - 1]))
            wordStart--;
        string word = prefix[wordStart..].ToLowerInvariant();
        bool isOperatorValue = wordStart > 0 && prefix[wordStart - 1] is ':' or '.';
        if (word.Length == 0 || isOperatorValue)
            return [];

        var completions = index is null ? VocabularyScan.Complete(reader, VocabularyFields, word) : Ranked(index, word);
        // Document frequencies include deleted pages until Lucene merges them away, and the index can be older than the reader.
        return completions.Where(term => IsLive(reader, term)).Select(term => prefix[..wordStart] + term);
    }

    // Evaluated lazily: the caller stops as soon as it has enough permitted suggestions.
    private static IEnumerable<string> Ranked(SuggestionIndex index, string word)
    {
        foreach (var completion in Widening(count => index.Complete(word, count)))
            yield return completion.Term;

        // Crawled text contains the same typing mistakes as queries, so an exact match does not prove the spelling.
        // A correction must be much more frequent than anything the typed letters match.
        int mostFrequent = index.Complete(word, 1) is [var best] ? best.Weight : 0;
        foreach (var correction in Widening(count => index.CompleteFuzzy(word, count)))
        {
            if (correction.Weight < (long)mostFrequent * CorrectionFrequencyRatio)
                yield break;
            yield return correction.Term;
        }
    }

    // SafeSearch and deleted pages can reject the best candidates, so ask for more until enough are accepted.
    private static IEnumerable<WeightedTerm> Widening(Func<int, IReadOnlyList<WeightedTerm>> complete)
    {
        int returned = 0;
        for (int count = MaximumSuggestions * 2; count <= MaximumVocabularyCandidates; count *= 4)
        {
            var terms = complete(count);
            for (; returned < terms.Count; returned++)
                yield return terms[returned];
            if (terms.Count < count)
                yield break;
        }
    }

    private static bool IsLive(IndexReader reader, string term)
    {
        var bytes = new BytesRef(term);
        return reader.Leaves.Any(leaf => VocabularyFields.Any(field =>
            leaf.AtomicReader.GetTerms(field)?.GetEnumerator() is { } terms && terms.SeekExact(bytes) &&
            terms.Docs(leaf.AtomicReader.LiveDocs, null, DocsFlags.NONE).NextDoc() != DocIdSetIterator.NO_MORE_DOCS));
    }

    private static int WordPosition(string candidate, string text)
    {
        int position = candidate.IndexOf(text, StringComparison.OrdinalIgnoreCase);
        while (position > 0 && char.IsLetterOrDigit(candidate[position - 1]))
            position = candidate.IndexOf(text, position + 1, StringComparison.OrdinalIgnoreCase);
        return position;
    }
}
