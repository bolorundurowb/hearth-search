namespace HearthSearch.Core.Crawling;

public enum CrawlJobStatus
{
    Running,
    Paused,
    Cancelled,
    Completed,
}

/// <summary>
/// The hosts a job may visit. An empty host list on a new job means the hosts of its seed URLs.
/// </summary>
public sealed record CrawlScope(
    IReadOnlyList<string> AllowedHosts, bool IncludeSubdomains = false, bool AllowExternal = false)
{
    public DateTimeOffset? FirstVisit { get; init; }
    public int? IntervalHours { get; init; }
    public string[] ExcludedPaths { get; init; } = [];
    public string[] ExcludedHosts { get; init; } = [];

    public static CrawlScope SeedHosts { get; } = new([]);

    public bool Allows(Uri url)
    {
        if (ExcludedPaths.Any(prefix => url.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal)))
            return false;
        if (ExcludedHosts.Any(host =>
            string.Equals(url.IdnHost, host, StringComparison.OrdinalIgnoreCase) ||
            url.IdnHost.EndsWith("." + host, StringComparison.OrdinalIgnoreCase)))
            return false;
        if (AllowExternal)
        {
            return true;
        }

        return AllowedHosts.Any(host =>
            string.Equals(url.IdnHost, host, StringComparison.OrdinalIgnoreCase) ||
            (IncludeSubdomains && url.IdnHost.EndsWith("." + host, StringComparison.OrdinalIgnoreCase)));
    }
}

/// <param name="MaximumPages">Maximum number of URLs the job may accept, including seeds and failed URLs.</param>
/// <param name="MaximumDepth">Maximum number of links between a seed and an accepted URL. Null sets no depth limit.</param>
public sealed record CrawlLimits(int MaximumPages = 100, int? MaximumDepth = 3);

public sealed record CrawlJobDefinition(IReadOnlyList<Uri> Seeds, CrawlScope Scope, CrawlLimits Limits);

public sealed record CrawlStatistics(long Pending, long Leased, long Completed, long Failed, long Cancelled);

public sealed record CrawlJob(
    string Id, CrawlJobDefinition Definition, CrawlJobStatus Status, CrawlStatistics Statistics);
