namespace HearthSearch.Core.Configuration;

public sealed class IndexingOptions : IValidatableOptions
{
    public const string SectionName = "Indexing";

    /// <summary>
    /// Path of the local Lucene index directory.
    /// </summary>
    public string Path { get; set; } = "data/index";

    /// <summary>
    /// How often the searcher checks for a refreshed index segment set.
    /// </summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How often pending index changes are durably committed.
    /// </summary>
    public TimeSpan CommitInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Number of applied changes that triggers a durable commit before CommitInterval has passed.
    /// </summary>
    public int MaximumUncommittedChanges { get; set; } = 1000;

    /// <summary>
    /// How often the background worker recomputes PageRank authority scores.
    /// </summary>
    public TimeSpan PageRankInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Damping factor used for PageRank computation.
    /// </summary>
    public double PageRankInternalLinkWeight { get; set; } = 1;
    public bool PageRankDistinctReferringHosts { get; set; }
    public double PageRankDampingFactor { get; set; } = 0.85;

    /// <summary>
    /// Maximum number of power iterations per PageRank computation.
    /// </summary>
    public int PageRankMaxIterations { get; set; } = 50;

    /// <summary>
    /// L1 convergence tolerance for PageRank power iteration.
    /// </summary>
    public double PageRankConvergenceTolerance { get; set; } = 1e-6;

    /// <summary>
    /// Minimum normalized authority score change required to enqueue a document for reindexing.
    /// </summary>
    public double PageRankMinimumScoreDelta { get; set; } = 1e-4;

    public IEnumerable<string> Validate()
    {
        if (!double.IsFinite(PageRankInternalLinkWeight) || PageRankInternalLinkWeight is <= 0 or > 1)
            yield return "PageRankInternalLinkWeight must be in (0, 1].";
        if (string.IsNullOrWhiteSpace(Path))
        {
            yield return "Indexing:Path must not be empty.";
        }

        if (RefreshInterval <= TimeSpan.Zero)
        {
            yield return "Indexing:RefreshInterval must be greater than zero.";
        }

        if (CommitInterval <= TimeSpan.Zero)
        {
            yield return "Indexing:CommitInterval must be greater than zero.";
        }

        if (MaximumUncommittedChanges < 1)
        {
            yield return "Indexing:MaximumUncommittedChanges must be at least 1.";
        }

        if (PageRankInterval <= TimeSpan.Zero)
        {
            yield return "Indexing:PageRankInterval must be greater than zero.";
        }

        if (!double.IsFinite(PageRankDampingFactor) || PageRankDampingFactor is <= 0 or >= 1)
        {
            yield return "Indexing:PageRankDampingFactor must be between 0 and 1 (exclusive).";
        }

        if (PageRankMaxIterations < 1)
        {
            yield return "Indexing:PageRankMaxIterations must be at least 1.";
        }

        if (!double.IsFinite(PageRankConvergenceTolerance) || PageRankConvergenceTolerance <= 0)
        {
            yield return "Indexing:PageRankConvergenceTolerance must be finite and greater than zero.";
        }

        if (!double.IsFinite(PageRankMinimumScoreDelta) || PageRankMinimumScoreDelta < 0)
        {
            yield return "Indexing:PageRankMinimumScoreDelta must be finite and non-negative.";
        }
    }
}
