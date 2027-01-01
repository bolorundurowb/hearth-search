namespace HearthSearch.Core.Configuration;

public sealed class SearchOptions : IValidatableOptions
{
    public const string SectionName = "Search";

    // Keeps the SafeSearch filter below Lucene's default limit of 1,024 clauses.
    private const int MaximumSafeSearchEntries = 500;

    /// <summary>
    /// Maximum number of candidate results retrieved before ranking.
    /// </summary>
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
    /// Maximum number of cached responses. Zero disables caching.
    /// </summary>
    public int CacheCapacity { get; set; } = 1000;

    public TimeSpan CacheDuration { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Words or phrases blocked by SafeSearch in addition to the built-in list.
    /// </summary>
    public string[] AdditionalSafeSearchTerms { get; set; } = [];

    /// <summary>
    /// Hosts blocked by SafeSearch, including their subdomains.
    /// </summary>
    public string[] SafeSearchBlockedHosts { get; set; } = [];

    public IEnumerable<string> Validate()
    {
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
    }
}
