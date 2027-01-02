namespace HearthSearch.Search;

/// <summary>
/// Counts a recently updated page as one page and an old page as a small fixed share of one. Without
/// that share, an index that has not changed for months would lose its ranking.
/// </summary>
internal readonly record struct PopularityDecay(double HalfLifeDays, DateTimeOffset Now, double MinimumWeight = 0.02)
{
    private const double MillisecondsPerDay = 86_400_000;

    /// <summary>Every page counts equally.</summary>
    public static PopularityDecay None => default;

    public bool Enabled => HalfLifeDays > 0;

    /// <param name="updatedAt">Unix milliseconds. Zero or less means that the time is unknown, which counts as old.</param>
    public float Weight(long updatedAt)
    {
        if (!Enabled)
            return 1;
        if (updatedAt <= 0)
            return (float)MinimumWeight;
        double days = Math.Max(0, Now.ToUnixTimeMilliseconds() - updatedAt) / MillisecondsPerDay;
        return (float)(MinimumWeight + (1 - MinimumWeight) * Math.Pow(2, -days / HalfLifeDays));
    }
}
