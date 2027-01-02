using System.Diagnostics;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Crawling;
using HearthSearch.Infrastructure.Persistence;

internal static class FrontierBenchmark
{
    private const int UrlCount = 50_000;
    private const int HostCount = 500;
    private const int LeaseRounds = 100;
    private const int LeaseSize = 16;

    public static async Task RunAsync(string databasePath)
    {
        var database = new DatabaseOptions { Path = databasePath };
        SchemaMigrator.Migrate(databasePath);
        await using var frontier = new AsyncCrawlFrontier(database, new CrawlingOptions(), TimeProvider.System);
        await frontier.CreateJobAsync("benchmark", new CrawlJobDefinition([new Uri("https://seed.test/")],
            new CrawlScope([], AllowExternal: true), new CrawlLimits(UrlCount + 1, 1)), CancellationToken.None);

        var enqueue = new List<double>();
        foreach (var batch in Enumerable.Range(0, UrlCount)
            .Select(i => new FrontierEntry(new Uri($"https://host{i % HostCount}.test/{i}"), 1, i % 7))
            .Chunk(database.BatchSize))
        {
            var start = Stopwatch.GetTimestamp();
            if (await frontier.EnqueueAsync("benchmark", batch, CancellationToken.None) != batch.Length)
                throw new InvalidOperationException("Unexpected enqueue result.");
            enqueue.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }

        var lease = new List<double>();
        var complete = new List<double>();
        for (int round = 0; round < LeaseRounds; round++)
        {
            var start = Stopwatch.GetTimestamp();
            var leases = await frontier.LeaseAsync(LeaseSize, CancellationToken.None);
            lease.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            if (leases.Count != LeaseSize)
                throw new InvalidOperationException("Unexpected lease count.");
            foreach (var item in leases)
            {
                start = Stopwatch.GetTimestamp();
                await frontier.CompleteAsync(item, CancellationToken.None);
                complete.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
        }

        var progress = new List<double>();
        for (int round = 0; round < LeaseRounds; round++)
        {
            var start = Stopwatch.GetTimestamp();
            if ((await frontier.ProgressAsync("benchmark", CancellationToken.None))!.HostCount != HostCount + 1)
                throw new InvalidOperationException("Unexpected host count.");
            progress.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }

        Console.WriteLine($"{UrlCount} pending URLs across {HostCount} hosts.");
        Report($"Enqueue {database.BatchSize} URLs", enqueue);
        Report($"Lease {LeaseSize} URLs", lease);
        Report("Complete one lease", complete);
        Report("Read job progress", progress);
    }

    private static void Report(string name, List<double> values)
    {
        values.Sort();
        double Percentile(double p) => values[(int)Math.Ceiling(values.Count * p) - 1];
        Console.WriteLine($"{name} p50/p95/p99: {Percentile(.50):F2}/{Percentile(.95):F2}/{Percentile(.99):F2} ms");
    }
}
