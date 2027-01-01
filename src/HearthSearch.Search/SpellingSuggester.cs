using HearthSearch.Core.Indexing;
using Lucene.Net.Analysis;
using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Util;

namespace HearthSearch.Search;

internal sealed class SpellingSuggester(Analyzer analyzer, SafeSearchPolicy safeSearch)
{
    private const int MinimumWordLength = 3;
    private const int MaximumCorrectedWords = 8;
    private const int MaximumFuzzyTerms = 200;

    private static readonly string[] Fields =
        [IndexFields.Title, IndexFields.Headings, IndexFields.Body, IndexFields.MediaText];

    /// <summary>Corrects words that do not occur in the index, or returns null when there is nothing to correct.</summary>
    public string? Suggest(IndexReader reader, ParsedQuery query, bool safe, CancellationToken cancellationToken)
    {
        int examined = 0;
        bool corrected = false;
        var clauses = new List<QueryClause>(query.Clauses.Count);
        foreach (var clause in query.Clauses)
        {
            string? replacement = null;
            if (clause is { Kind: QueryClauseKind.Word, Excluded: false } && clause.Value.Length >= MinimumWordLength &&
                TextAnalysis.Terms(analyzer, clause.Value) is [var term] && term == clause.Value &&
                Fields.All(field => reader.DocFreq(new Term(field, term)) == 0) &&
                examined++ < MaximumCorrectedWords)
            {
                cancellationToken.ThrowIfCancellationRequested();
                replacement = ClosestTerm(reader, term, safe);
            }

            corrected |= replacement is not null;
            clauses.Add(replacement is null ? clause : clause with { Value = replacement });
        }

        if (!corrected)
            return null;
        string suggestion = new ParsedQuery(clauses).ToString();
        return !safe || safeSearch.Allows(suggestion) ? suggestion : null;
    }

    private string? ClosestTerm(IndexReader reader, string word, bool safe)
    {
        int maximumEdits = word.Length <= 4 ? 1 : 2;
        var candidates = new Dictionary<string, (float Similarity, int Documents)>(StringComparer.Ordinal);
        foreach (string field in Fields)
        {
            var terms = MultiFields.GetTerms(reader, field);
            if (terms is null)
                continue;

            var matches = new FuzzyTermsEnum(
                terms, new AttributeSource(), new Term(field, word), maximumEdits, prefixLength: 1, transpositions: true);
            var similarity = matches.Attributes.AddAttribute<IBoostAttribute>();
            for (int count = 0; count < MaximumFuzzyTerms && matches.MoveNext(); count++)
            {
                string term = matches.Term.Utf8ToString();
                candidates.TryGetValue(term, out var known);
                candidates[term] = (Math.Max(known.Similarity, similarity.Boost), known.Documents + matches.DocFreq);
            }
        }

        return candidates
            .Where(candidate => !safe || safeSearch.Allows(candidate.Key))
            .OrderByDescending(candidate => candidate.Value.Similarity)
            .ThenByDescending(candidate => candidate.Value.Documents)
            .ThenBy(candidate => candidate.Key, StringComparer.Ordinal)
            .Select(candidate => candidate.Key)
            .FirstOrDefault();
    }
}
