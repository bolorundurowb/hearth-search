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

    public IEnumerable<string> Validate()
    {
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
    }
}
