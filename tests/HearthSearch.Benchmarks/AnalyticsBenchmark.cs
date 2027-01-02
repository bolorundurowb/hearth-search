using System.Diagnostics;
using HearthSearch.Core.Configuration;
using HearthSearch.Infrastructure.Persistence;

internal static class AnalyticsBenchmark
{
    private const int Records = 1_000_000;
    private const int Flushes = 200;

    public static async Task RunAsync()
    {
        var directory = Directory.CreateTempSubdirectory("hearth-analytics-benchmark-");
        try
        {
            var database = new DatabaseOptions { Path = Path.Combine(directory.FullName, "hearth.db") };
            SchemaMigrator.Migrate(database.Path);
            await using var analytics = new SearchAnalytics(database, new BrowserOptions { SearchAnalytics = true }, TimeProvider.System);
            foreach (int threads in new[] { 1, Environment.ProcessorCount })
            {
                var timer = Stopwatch.StartNew();
                Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, _ =>
                {
                    for (int i = 0; i < Records; i++) analytics.RecordSearch(i % 3000, i % 10 == 0);
                });
                Console.WriteLine($"{threads} thread(s): {timer.Elapsed.TotalNanoseconds / ((long)Records * threads):F0} ns per search overall");
            }

            await analytics.FlushAsync(CancellationToken.None);
            var durations = new double[Flushes];
            for (int i = 0; i < Flushes; i++)
            {
                for (int j = 0; j < 100; j++) analytics.RecordSearch(j * 120, j % 10 == 0);
                long started = Stopwatch.GetTimestamp();
                await analytics.FlushAsync(CancellationToken.None);
                durations[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
            Array.Sort(durations);
            Console.WriteLine($"Save of one minute of totals: p50 {durations[Flushes / 2]:F1} ms, p95 {durations[Flushes * 95 / 100]:F1} ms");
        }
        finally { directory.Delete(true); }
    }
}
