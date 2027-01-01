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
    private const int MaximumVocabularyTerms = 500;

    private static readonly string[] TitleFields = [IndexFields.Title, IndexFields.Headings];
    private static readonly string[] VocabularyFields = [.. TitleFields, IndexFields.Body];
    private static readonly HashSet<string> LoadedFields = [.. TitleFields];

    public IReadOnlyList<string> Suggest(
        IndexSearcher searcher, string prefix, IReadOnlyList<string> history, bool safe, CancellationToken cancellationToken)
    {
        var suggestions = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { prefix.Trim() };
        AddAll(history);
        if (suggestions.Count < MaximumSuggestions)
            AddAll(TitlesAndHeadings(searcher, prefix, safe));
        cancellationToken.ThrowIfCancellationRequested();
        if (suggestions.Count < MaximumSuggestions)
            AddAll(VocabularyCompletions(searcher.IndexReader, prefix));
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

    private IEnumerable<string> VocabularyCompletions(IndexReader reader, string prefix)
    {
        int wordStart = prefix.Length;
        while (wordStart > 0 && char.IsLetterOrDigit(prefix[wordStart - 1]))
            wordStart--;
        string word = prefix[wordStart..].ToLowerInvariant();
        bool isOperatorValue = wordStart > 0 && prefix[wordStart - 1] is ':' or '.';
        if (word.Length == 0 || isOperatorValue)
            return [];

        var documents = new Dictionary<string, int>(StringComparer.Ordinal);
        var prefixBytes = new BytesRef(word);
        foreach (string field in VocabularyFields)
        {
            var terms = MultiFields.GetTerms(reader, field)?.GetEnumerator();
            if (terms is null || terms.SeekCeil(prefixBytes) == TermsEnum.SeekStatus.END)
                continue;

            int scanned = 0;
            do
            {
                if (!StringHelper.StartsWith(terms.Term, prefixBytes))
                    break;
                string term = terms.Term.Utf8ToString();
                documents[term] = documents.GetValueOrDefault(term) + terms.DocFreq;
            }
            while (++scanned < MaximumVocabularyTerms && terms.MoveNext());
        }

        return documents
            .OrderByDescending(term => term.Value)
            .ThenBy(term => term.Key, StringComparer.Ordinal)
            .Select(term => prefix[..wordStart] + term.Key);
    }

    private static int WordPosition(string candidate, string text)
    {
        int position = candidate.IndexOf(text, StringComparison.OrdinalIgnoreCase);
        while (position > 0 && char.IsLetterOrDigit(candidate[position - 1]))
            position = candidate.IndexOf(text, position + 1, StringComparison.OrdinalIgnoreCase);
        return position;
    }
}
