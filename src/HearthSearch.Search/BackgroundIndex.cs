using System.Diagnostics;
using HearthSearch.Core.Diagnostics;

namespace HearthSearch.Search;

/// <summary>
/// Keeps a derived in-memory index close to the published search index. Requests never wait for a build: they use the
/// previous index, or none before the first build completes. Only requests start builds, so an idle instance does no work.
/// </summary>
internal sealed class BackgroundIndex<T>(string activityName, Func<Activity?, (T Index, long Generation)> build)
    where T : class
{
    // A crawl publishes changes every second. Resting for a multiple of the build time bounds the cost to about 5% of one core.
    private const int RestFactor = 20;

    private sealed record Snapshot(T Index, long Generation);

    private volatile Snapshot? current;
    private int building;
    private long notBefore;

    /// <summary>Returns the latest index and starts a background build when it is older than the generation.</summary>
    public T? Get(long generation)
    {
        var snapshot = current;
        if ((snapshot is null || snapshot.Generation < generation) &&
            Stopwatch.GetTimestamp() >= Interlocked.Read(ref notBefore) &&
            Interlocked.CompareExchange(ref building, 1, 0) == 0)
            _ = Task.Run(Build);
        return snapshot?.Index;
    }

    private void Build()
    {
        long started = Stopwatch.GetTimestamp();
        using var activity = HearthSearchTelemetry.ActivitySource.StartActivity(activityName);
        try
        {
            var (index, generation) = build(activity);
            current = new Snapshot(index, generation);
        }
        catch (Exception error)
        {
            // Suggestions are optional. The previous index stays in use and a later request tries again.
            activity?.SetStatus(ActivityStatusCode.Error, error.Message);
        }
        finally
        {
            long finished = Stopwatch.GetTimestamp();
            Interlocked.Exchange(ref notBefore, finished + (finished - started) * RestFactor);
            Volatile.Write(ref building, 0);
        }
    }
}
