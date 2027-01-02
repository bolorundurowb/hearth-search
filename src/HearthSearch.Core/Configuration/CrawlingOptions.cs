namespace HearthSearch.Core.Configuration;

public sealed class CrawlingOptions : IValidatableOptions
{
    public const string SectionName = "Crawling";

    /// <summary>
    /// Maximum number of pages fetched at the same time across all hosts.
    /// </summary>
    public int GlobalFetchConcurrency { get; set; } = 16;

    /// <summary>
    /// Maximum number of pages fetched at the same time for one host.
    /// </summary>
    public int PerHostConcurrency { get; set; } = 2;

    /// <summary>
    /// Maximum number of workers extracting text from fetched pages.
    /// </summary>
    public int ParseWorkers { get; set; } = Math.Min(4, Environment.ProcessorCount);

    /// <summary>
    /// Maximum number of items held in each bounded hand-off between pipeline stages.
    /// </summary>
    public int BoundedStageCapacity { get; set; } = 256;

    /// <summary>
    /// Page budget of a new public-web crawl that does not set its own limit.
    /// </summary>
    public int OpenWebPageBudget { get; set; } = 10_000;

    /// <summary>
    /// Largest page limit that a new crawl may request.
    /// </summary>
    public int MaximumPageBudget { get; set; } = 100_000;

    /// <summary>
    /// How long a crawled page may pass before it is scheduled for refresh.
    /// </summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// How long a worker owns a URL before another worker may recover it.
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Maximum number of times a URL is leased before it is marked as failed.
    /// </summary>
    public int MaximumAttempts { get; set; } = 5;

    /// <summary>
    /// Delay before the first retry. The delay doubles for each later attempt.
    /// </summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Upper limit for the calculated retry delay. A longer delay requested by a server is still respected.
    /// </summary>
    public TimeSpan RetryMaximumDelay { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// User-Agent header sent on crawler HTTP requests and matched against robots.txt rules.
    /// </summary>
    public string UserAgent { get; set; } = "HearthSearchBot/1.0 (+https://github.com/bolorundurowb/hearth-search)";

    /// <summary>
    /// Maximum time allowed for a single HTTP fetch request before it is cancelled.
    /// </summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Maximum number of response body bytes read for a single fetched document.
    /// </summary>
    public long MaximumResponseBytes { get; set; } = 5 * 1024 * 1024;

    /// <summary>
    /// Maximum number of HTTP redirects followed for a single fetch.
    /// </summary>
    public int MaximumRedirects { get; set; } = 5;

    /// <summary>
    /// Minimum delay between consecutive requests to the same host.
    /// </summary>
    public TimeSpan PerHostMinimumDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// How long a fetched robots.txt policy is cached per origin.
    /// </summary>
    public TimeSpan RobotsCacheDuration { get; set; } = TimeSpan.FromHours(6);

    /// <summary>
    /// Explicitly permitted internal hosts that may resolve to private, loopback or link-local addresses.
    /// </summary>
    public string[] AllowedInternalHosts { get; set; } = [];

    public IEnumerable<string> Validate()
    {
        if (GlobalFetchConcurrency < 1)
        {
            yield return "Crawling:GlobalFetchConcurrency must be at least 1.";
        }

        if (PerHostConcurrency < 1)
        {
            yield return "Crawling:PerHostConcurrency must be at least 1.";
        }

        if (PerHostConcurrency > GlobalFetchConcurrency)
        {
            yield return "Crawling:PerHostConcurrency must not exceed Crawling:GlobalFetchConcurrency.";
        }

        if (ParseWorkers < 1)
        {
            yield return "Crawling:ParseWorkers must be at least 1.";
        }

        if (BoundedStageCapacity < 1)
        {
            yield return "Crawling:BoundedStageCapacity must be at least 1.";
        }

        if (OpenWebPageBudget < 1)
        {
            yield return "Crawling:OpenWebPageBudget must be at least 1.";
        }

        if (MaximumPageBudget < OpenWebPageBudget)
        {
            yield return "Crawling:MaximumPageBudget must be at least Crawling:OpenWebPageBudget.";
        }

        if (RefreshInterval <= TimeSpan.Zero)
        {
            yield return "Crawling:RefreshInterval must be greater than zero.";
        }

        if (LeaseDuration <= TimeSpan.Zero)
        {
            yield return "Crawling:LeaseDuration must be greater than zero.";
        }

        if (MaximumAttempts < 1)
        {
            yield return "Crawling:MaximumAttempts must be at least 1.";
        }

        if (RetryBaseDelay <= TimeSpan.Zero)
        {
            yield return "Crawling:RetryBaseDelay must be greater than zero.";
        }

        if (RetryMaximumDelay < RetryBaseDelay)
        {
            yield return "Crawling:RetryMaximumDelay must be at least Crawling:RetryBaseDelay.";
        }

        if (string.IsNullOrWhiteSpace(UserAgent))
        {
            yield return "Crawling:UserAgent must not be empty.";
        }

        if (RequestTimeout <= TimeSpan.Zero)
        {
            yield return "Crawling:RequestTimeout must be greater than zero.";
        }

        if (MaximumResponseBytes < 1)
        {
            yield return "Crawling:MaximumResponseBytes must be at least 1.";
        }

        if (MaximumRedirects < 0)
        {
            yield return "Crawling:MaximumRedirects must not be negative.";
        }

        if (PerHostMinimumDelay < TimeSpan.Zero)
        {
            yield return "Crawling:PerHostMinimumDelay must not be negative.";
        }

        if (RobotsCacheDuration <= TimeSpan.Zero)
        {
            yield return "Crawling:RobotsCacheDuration must be greater than zero.";
        }
    }
}
