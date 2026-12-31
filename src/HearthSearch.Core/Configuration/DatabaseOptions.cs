namespace HearthSearch.Core.Configuration;

public sealed class DatabaseOptions : IValidatableOptions
{
    public const string SectionName = "Database";

    /// <summary>
    /// Path of the embedded Turso database file.
    /// </summary>
    public string Path { get; set; } = "data/hearth.db";

    /// <summary>
    /// Maximum number of records written in one batch.
    /// </summary>
    public int BatchSize { get; set; } = 100;

    /// <summary>
    /// Maximum number of bytes written in one batch.
    /// </summary>
    public int MaximumBatchBytes { get; set; } = 1_048_576;

    /// <summary>
    /// Maximum time a partially filled batch may wait before it is flushed.
    /// </summary>
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromMilliseconds(250);

    public IEnumerable<string> Validate()
    {
        if (string.IsNullOrWhiteSpace(Path))
        {
            yield return "Database:Path must not be empty.";
        }

        if (BatchSize < 1)
        {
            yield return "Database:BatchSize must be at least 1.";
        }

        if (MaximumBatchBytes < 1)
        {
            yield return "Database:MaximumBatchBytes must be at least 1.";
        }

        if (FlushInterval <= TimeSpan.Zero)
        {
            yield return "Database:FlushInterval must be greater than zero.";
        }
    }
}
