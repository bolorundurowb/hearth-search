namespace HearthSearch.Core.Configuration;

public sealed class SearchOptions : IValidatableOptions
{
    public const string SectionName = "Search";

    /// <summary>
    /// Maximum number of candidate results retrieved before ranking.
    /// </summary>
    public int CandidateCount { get; set; } = 200;

    /// <summary>
    /// Number of results returned in one page.
    /// </summary>
    public int PageSize { get; set; } = 10;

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
    }
}
