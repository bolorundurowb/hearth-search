using HearthSearch.Core.Indexing;
using HearthSearch.Core.Search;
using Lucene.Net.Analysis;
using Lucene.Net.Index;
using Lucene.Net.Search;

namespace HearthSearch.Search;

internal sealed class SearchQueryBuilder(Analyzer analyzer, SafeSearchPolicy safeSearch, float proximityBoost)
{
    private const float TieBreaker = 0.1f;

    private static readonly (string Field, float Boost)[] PageFields =
        [(IndexFields.Title, 3f), (IndexFields.Headings, 2f), (IndexFields.Body, 1f)];

    private static readonly (string Field, float Boost)[] WebFields = [.. PageFields, (IndexFields.IncomingAnchor, 0.5f)];

    private static readonly (string Field, float Boost)[] MediaFields =
        [(IndexFields.MediaText, 4f), .. PageFields];

    /// <summary>Returns null when the query contains nothing to search for.</summary>
    public Query? Build(ParsedQuery parsed, string? mediaKind, bool safe, string? language, SearchFilters? filters = null)
    {
        var fields = mediaKind is null ? WebFields : MediaFields;
        var query = new BooleanQuery(disableCoord: true);
        var words = new BooleanQuery();
        bool hasPositiveClause = false;

        foreach (var clause in parsed.Clauses)
        {
            if (clause.Kind is not (QueryClauseKind.Word or QueryClauseKind.Phrase))
                continue;
            string[] terms = TextAnalysis.Terms(analyzer, clause.Value);
            if (terms.Length == 0)
                continue;

            if (clause.Excluded)
            {
                // Media text is checked per item, so one excluded image does not hide the rest of its page.
                foreach (var (field, _) in fields.Where(f => f.Field != IndexFields.MediaText))
                    query.Add(FieldQuery(field, terms), Occur.MUST_NOT);
            }
            else if (clause.Kind == QueryClauseKind.Phrase)
            {
                query.Add(TextQuery(fields, terms), Occur.MUST);
                hasPositiveClause = true;
            }
            else
            {
                words.Add(TextQuery(fields, terms), Occur.SHOULD);
            }
        }

        int wordCount = words.Clauses.Count;
        if (wordCount > 0)
        {
            words.MinimumNumberShouldMatch = RequiredWords(wordCount);
            query.Add(words, Occur.MUST);
            hasPositiveClause = true;
        }

        if (mediaKind is null && proximityBoost > 0)
        {
            var terms = parsed.Clauses.Where(c => c.Kind == QueryClauseKind.Word && !c.Excluded)
                .SelectMany(c => TextAnalysis.Terms(analyzer, c.Value)).Take(8).ToArray();
            if (terms.Length >= 2)
                foreach (var (field, _) in fields.Where(f => f.Field != IndexFields.MediaText))
                {
                    var nearby = new PhraseQuery { Slop = 4, Boost = proximityBoost };
                    foreach (string term in terms) nearby.Add(new Term(field, term));
                    query.Add(nearby, Occur.SHOULD);
                }
        }
        hasPositiveClause |= AddFilter(query, parsed, QueryClauseKind.Site, HostQuery);
        if (mediaKind is null)
        {
            hasPositiveClause |= AddFilter(query, parsed, QueryClauseKind.FileType,
                value => new TermQuery(new Term(IndexFields.FileExtension, value)));
        }

        if (!hasPositiveClause)
            return null;
        if (mediaKind is not null)
            query.Add(Filter(new TermQuery(new Term(IndexFields.MediaKind, mediaKind))), Occur.MUST);
        if (!string.IsNullOrWhiteSpace(language))
            query.Add(Filter(new TermQuery(new Term(IndexFields.Language, language.Trim().ToLowerInvariant()))), Occur.MUST);
        if (filters?.Domain is { } domain)
            query.Add(Filter(HostQuery(domain)), Occur.MUST);
        if (filters?.From != null || filters?.To != null)
        {
            // Zero and negative timestamps identify undated documents.
            long lower = Math.Max(1, filters.From is { } from ? Milliseconds(from, TimeOnly.MinValue) : 1);
            long upper = filters.To is { } to ? Milliseconds(to, TimeOnly.MaxValue) : long.MaxValue;
            query.Add(Filter(NumericRangeQuery.NewInt64Range(IndexFields.UpdatedAt, lower, upper, true, true)), Occur.MUST);
        }
        if (safe)
            safeSearch.AddExclusions(query);
        return query;
    }

    private static long Milliseconds(DateOnly day, TimeOnly time) =>
        new DateTimeOffset(day.ToDateTime(time, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    // One or two words must all match. Longer queries tolerate some missing words,
    // because the index keeps stop words and natural-language questions rarely match in full.
    internal static int RequiredWords(int count) => count <= 2 ? count : (int)Math.Ceiling(count * 0.6);

    internal static Query FieldQuery(string field, string[] terms)
    {
        if (terms.Length == 1)
            return new TermQuery(new Term(field, terms[0]));
        var phrase = new PhraseQuery();
        foreach (string term in terms)
            phrase.Add(new Term(field, term));
        return phrase;
    }

    internal static Query HostQuery(string host) => new BooleanQuery
    {
        { new TermQuery(new Term(IndexFields.Host, host)), Occur.SHOULD },
        { new WildcardQuery(new Term(IndexFields.Host, $"*.{host}")), Occur.SHOULD },
    };

    // A zero boost keeps filters from contributing to the BM25 score.
    internal static Query Filter(Query query) => new ConstantScoreQuery(query) { Boost = 0f };

    private static DisjunctionMaxQuery TextQuery((string Field, float Boost)[] fields, string[] terms)
    {
        var query = new DisjunctionMaxQuery(TieBreaker);
        foreach (var (field, boost) in fields)
        {
            var fieldQuery = FieldQuery(field, terms);
            fieldQuery.Boost = boost;
            query.Add(fieldQuery);
        }

        return query;
    }

    private static bool AddFilter(
        BooleanQuery query, ParsedQuery parsed, QueryClauseKind kind, Func<string, Query> createQuery)
    {
        var included = new BooleanQuery();
        foreach (var clause in parsed.Clauses.Where(clause => clause.Kind == kind))
        {
            if (clause.Excluded)
                query.Add(createQuery(clause.Value), Occur.MUST_NOT);
            else
                included.Add(createQuery(clause.Value), Occur.SHOULD);
        }

        if (included.Clauses.Count == 0)
            return false;
        query.Add(Filter(included), Occur.MUST);
        return true;
    }
}
