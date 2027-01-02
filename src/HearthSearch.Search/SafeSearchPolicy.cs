using HearthSearch.Core.Configuration;
using HearthSearch.Core.Indexing;
using Lucene.Net.Analysis;
using Lucene.Net.Search;

namespace HearthSearch.Search;

// A text blocklist applied when querying, so list changes take effect without rebuilding the index.
internal sealed class SafeSearchPolicy
{
    private static readonly string[] BuiltInTerms =
    [
        "porn", "porno", "pornography", "pornographic", "hentai", "nsfw", "camgirl", "camgirls",
        "blowjob", "handjob", "cumshot", "gangbang", "milf", "xxx videos", "xxx movies",
        "sex videos", "sex cams", "adult videos", "live sex",
    ];

    private static readonly string[] CheckedFields =
        [IndexFields.Title, IndexFields.Headings, IndexFields.Body, IndexFields.MediaText, IndexFields.IncomingAnchor];

    private readonly Analyzer analyzer;
    private readonly string[][] blockedSequences;
    private readonly string[] blockedHosts;

    public SafeSearchPolicy(Analyzer analyzer, SearchOptions options)
    {
        this.analyzer = analyzer;
        blockedSequences = BuiltInTerms.Concat(options.AdditionalSafeSearchTerms)
            .Select(term => TextAnalysis.Terms(analyzer, term))
            .Where(terms => terms.Length > 0)
            .ToArray();
        blockedHosts = options.SafeSearchBlockedHosts
            .Select(ParsedQuery.NormalizeHost)
            .OfType<string>()
            .ToArray();
        BlockedPages = new CachingWrapperFilter(new QueryWrapperFilter(BlockedQuery()));
    }

    /// <summary>Matches the pages that SafeSearch hides. The result is cached for each immutable index segment.</summary>
    public Filter BlockedPages { get; }

    public void AddExclusions(BooleanQuery query) => query.Add(BlockedQuery(), Occur.MUST_NOT);

    private BooleanQuery BlockedQuery()
    {
        // Grouped into one clause so that the list does not consume the query's own clause limit.
        var blocked = new BooleanQuery(disableCoord: true);
        foreach (string field in CheckedFields)
        {
            var fieldQuery = new BooleanQuery(disableCoord: true);
            foreach (string[] terms in blockedSequences)
                fieldQuery.Add(SearchQueryBuilder.FieldQuery(field, terms), Occur.SHOULD);
            blocked.Add(fieldQuery, Occur.SHOULD);
        }

        foreach (string host in blockedHosts)
            blocked.Add(SearchQueryBuilder.HostQuery(host), Occur.SHOULD);
        return blocked;
    }

    public bool Allows(string text)
    {
        string[] terms = TextAnalysis.Terms(analyzer, text);
        return !blockedSequences.Any(sequence => TextAnalysis.ContainsSequence(terms, sequence));
    }

    public bool AllowsUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        string host = uri.IdnHost.ToLowerInvariant();
        if (blockedHosts.Any(blocked => host == blocked || host.EndsWith($".{blocked}", StringComparison.Ordinal)))
            return false;

        string words = string.Concat(Uri.UnescapeDataString(url).Select(c => char.IsLetterOrDigit(c) ? c : ' '));
        return Allows(words);
    }
}
