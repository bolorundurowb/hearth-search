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
    /// How long a crawled page may pass before it is scheduled for refresh.
    /// </summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromDays(30);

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

        if (RefreshInterval <= TimeSpan.Zero)
        {
            yield return "Crawling:RefreshInterval must be greater than zero.";
        }
    }
}
