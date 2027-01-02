namespace HearthSearch.Core.Configuration;

public sealed class SearchOptions : IValidatableOptions
{
    public const string SectionName = "Search";

    // Keeps the SafeSearch filter below Lucene's default limit of 1,024 clauses.
    private const int MaximumSafeSearchEntries = 500;

    /// <summary>
    /// Maximum number of candidate results retrieved before ranking.
    /// </summary>
    public int NearDuplicateDistance { get; set; } = 3;
    public int DomainResultLimit { get; set; } = 3;
    public float ProximityBoost { get; set; } = 0.15f;
    public int CandidateCount { get; set; } = 200;

    /// <summary>
    /// Number of results returned in one page.
    /// </summary>
    public int PageSize { get; set; } = 10;

    /// <summary>
    /// Maximum number of images or videos returned for a media search.
    /// </summary>
    public int MediaResultLimit { get; set; } = 60;

    /// <summary>
    /// Maximum query length in characters.
    /// </summary>
    public int MaximumQueryLength { get; set; } = 256;

    /// <summary>
    /// Maximum number of searches and suggestion lookups executed at the same time.
    /// </summary>
    public int MaximumConcurrentQueries { get; set; } = Environment.ProcessorCount;

    /// <summary>
    /// Maximum number of distinct words kept in memory for autocomplete. The most frequent words are kept.
    /// </summary>
    public int SuggestionVocabularyLimit { get; set; } = 250_000;

    /// <summary>
    /// Maximum number of pages read to learn which words follow each other. Zero disables next-word suggestions.
    /// </summary>
    public int SuggestionPageLimit { get; set; } = 20_000;

    /// <summary>
    /// Days after which an unchanged page counts about half as much towards next-word suggestions. Zero counts every
    /// page equally.
    /// </summary>
    public double SuggestionHalfLifeDays { get; set; } = 30.0;

    /// <summary>
    /// Maximum number of cached responses. Zero disables caching.
    /// </summary>
    public int CacheCapacity { get; set; } = 1000;

    public TimeSpan CacheDuration { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Whether SafeSearch is enabled by default for searches that do not specify a preference.
    /// </summary>
    public bool DefaultSafeSearch { get; set; } = true;

    /// <summary>
    /// Words or phrases blocked by SafeSearch in addition to the built-in list.
    /// </summary>
    public string[] AdditionalSafeSearchTerms { get; set; } = [];

    /// <summary>
    /// Hosts blocked by SafeSearch, including their subdomains.
    /// </summary>
    public string[] SafeSearchBlockedHosts { get; set; } = [];

    /// <summary>
    /// Weight applied to the normalized BM25 text score during reranking.
    /// </summary>
    public double TextWeight { get; set; } = 0.70;

    /// <summary>
    /// Weight applied to the normalized PageRank authority score during reranking.
    /// </summary>
    public double AuthorityWeight { get; set; } = 0.20;

    /// <summary>
    /// Weight applied to the normalized freshness score during reranking.
    /// </summary>
    public double FreshnessWeight { get; set; } = 0.10;

    /// <summary>
    /// Half-life in days used to decay document freshness scores.
    /// </summary>
    public double FreshnessHalfLifeDays { get; set; } = 30.0;

    public IEnumerable<string> Validate()
    {
        if (NearDuplicateDistance is < -1 or > 8 || DomainResultLimit < 0 || !float.IsFinite(ProximityBoost) || ProximityBoost is < 0 or > 1)
            yield return "Invalid search quality options.";
        if (CandidateCount < 1)
        {
            yield return "Search:CandidateCount must be at least 1.";
        }

        if (PageSize < 1)
        {
            yield return "Search:PageSize must be at least 1.";
        }

        if (CandidateCount < PageSize)
        {
            yield return "Search:CandidateCount must be at least Search:PageSize.";
        }

        if (MediaResultLimit < 1)
        {
            yield return "Search:MediaResultLimit must be at least 1.";
        }

        if (MaximumQueryLength < 1)
        {
            yield return "Search:MaximumQueryLength must be at least 1.";
        }

        if (MaximumConcurrentQueries < 1)
        {
            yield return "Search:MaximumConcurrentQueries must be at least 1.";
        }

        if (SuggestionVocabularyLimit < 1)
        {
            yield return "Search:SuggestionVocabularyLimit must be at least 1.";
        }

        if (SuggestionPageLimit < 0)
        {
            yield return "Search:SuggestionPageLimit must not be negative.";
        }

        if (!double.IsFinite(SuggestionHalfLifeDays) || SuggestionHalfLifeDays < 0)
        {
            yield return "Search:SuggestionHalfLifeDays must be finite and non-negative.";
        }

        if (CacheCapacity < 0)
        {
            yield return "Search:CacheCapacity must not be negative.";
        }

        if (CacheDuration <= TimeSpan.Zero)
        {
            yield return "Search:CacheDuration must be greater than zero.";
        }

        if (AdditionalSafeSearchTerms.Length > MaximumSafeSearchEntries)
        {
            yield return $"Search:AdditionalSafeSearchTerms must not exceed {MaximumSafeSearchEntries} entries.";
        }

        if (SafeSearchBlockedHosts.Length > MaximumSafeSearchEntries)
        {
            yield return $"Search:SafeSearchBlockedHosts must not exceed {MaximumSafeSearchEntries} entries.";
        }

        if (SafeSearchBlockedHosts.Any(host => Uri.CheckHostName(host) == UriHostNameType.Unknown))
        {
            yield return "Search:SafeSearchBlockedHosts must contain only host names.";
        }

        if (!double.IsFinite(TextWeight) || TextWeight < 0)
        {
            yield return "Search:TextWeight must be finite and non-negative.";
        }

        if (!double.IsFinite(AuthorityWeight) || AuthorityWeight < 0)
        {
            yield return "Search:AuthorityWeight must be finite and non-negative.";
        }

        if (!double.IsFinite(FreshnessWeight) || FreshnessWeight < 0)
        {
            yield return "Search:FreshnessWeight must be finite and non-negative.";
        }

        if (double.IsFinite(TextWeight) && double.IsFinite(AuthorityWeight) && double.IsFinite(FreshnessWeight) &&
            TextWeight + AuthorityWeight + FreshnessWeight <= 0)
        {
            yield return "Search ranking weights must sum to a positive value.";
        }

        if (!double.IsFinite(FreshnessHalfLifeDays) || FreshnessHalfLifeDays <= 0)
        {
            yield return "Search:FreshnessHalfLifeDays must be finite and greater than zero.";
        }
    }
}
