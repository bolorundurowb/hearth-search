using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using HearthSearch.Api;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Crawling;
using HearthSearch.Core.Diagnostics;
using HearthSearch.Core.Persistence;
using HearthSearch.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Runs the complete application against a synthetic site while sending searches at a fixed rate.
/// Exits with an exception when a durability or boundedness invariant is broken.
/// </summary>
internal static class MixedBenchmark
{
    private const int TopicCount = 50;

    public static async Task RunAsync(int documents, double minutes, int queriesPerSecond, int hosts)
    {
        var directory = Directory.CreateTempSubdirectory("hearth-mixed-benchmark-");
        try
        {
            await RunAsync(directory.FullName, documents, TimeSpan.FromMinutes(minutes), queriesPerSecond, hosts);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task RunAsync(string root, int documents, TimeSpan duration, int queriesPerSecond, int hosts)
    {
        Console.WriteLine($"{RuntimeInformation.FrameworkDescription}; {RuntimeInformation.OSDescription}; " +
            $"{RuntimeInformation.ProcessArchitecture}; {Environment.ProcessorCount} processors; " +
            $"{GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1048576} MiB available");
        Console.WriteLine($"{documents} documents; {duration.TotalMinutes} minutes; {queriesPerSecond} queries/s; {hosts} crawl hosts");

        var random = new Random(42);
        string[] vocabulary = Enumerable.Range(0, 20_000).Select(_ => RandomWord(random)).Distinct().ToArray();
        var database = new DatabaseOptions { Path = Path.Combine(root, "hearth.db") };
        SchemaMigrator.Migrate(database.Path);
        await SeedAsync(database, documents, vocabulary, random);

        await using var site = new SyntheticSite(hosts, vocabulary);
        await site.StartAsync(CancellationToken.None);

        int queued = 0, maximumQueued = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter.Name == HearthSearchTelemetry.MeterName && instrument.Name == "database.queue.items")
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<int>((_, change, _, _) =>
        {
            int now = Interlocked.Add(ref queued, change);
            int seen;
            while (now > (seen = Volatile.Read(ref maximumQueued)))
                Interlocked.CompareExchange(ref maximumQueued, now, seen);
        });
        listener.Start();

        string[] arguments = [
            "--urls", "http://127.0.0.1:0", "--Database:Path", database.Path,
            "--Indexing:Path", Path.Combine(root, "index"), "--Logging:LogLevel:Default", "Warning",
            .. site.Hosts.SelectMany((host, i) => new[] { $"--Crawling:AllowedInternalHosts:{i}", host })];
        await using (var app = HearthSearch.Api.Program.BuildApplication(arguments))
        {
            var timer = Stopwatch.StartNew();
            await app.StartAsync();
            Console.WriteLine($"Start-up: {timer.Elapsed.TotalSeconds:F1} s");
            string address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var index = app.Services.GetRequiredService<IndexWorker>();
            var source = app.Services.GetRequiredService<LuceneSearcherSource>();
            await DrainAsync(index);
            Console.WriteLine($"Initial index of {documents} documents: {timer.Elapsed.TotalSeconds:F1} s");

            if (documents >= TopicCount * 20)
                await ReportRelevanceAsync(client);

            await app.Services.GetRequiredService<ICrawlFrontier>().CreateJobAsync("mixed", new CrawlJobDefinition(
                site.Seeds, CrawlScope.SeedHosts, new CrawlLimits(int.MaxValue, int.MaxValue)), CancellationToken.None);

            var latencies = new ConcurrentBag<double>();
            var lags = new ConcurrentBag<double>();
            int failures = 0;
            long maximumPending = 0;
            var memory = new List<double>();
            using var stop = new CancellationTokenSource(duration);
            timer.Restart();

            var sampling = RepeatAsync(TimeSpan.FromSeconds(5), stop.Token, () =>
            {
                maximumPending = Math.Max(maximumPending, index.Status.Pending);
                using var process = Process.GetCurrentProcess();
                memory.Add(process.WorkingSet64 / 1048576d);
                if (memory.Count % 12 == 0)
                    Console.WriteLine($"{timer.Elapsed:hh\\:mm\\:ss} pages={site.ServedCount} pending={index.Status.Pending} " +
                        $"failures={index.Status.Failures} workingSet={memory[^1]:F0}MiB heap={GC.GetTotalMemory(false) / 1048576}MiB gcPause={GC.GetTotalPauseDuration().TotalSeconds:F1}s " +
                        $"queueMax={Volatile.Read(ref maximumQueued)} segments={source.Current.Search(searcher => searcher.IndexReader.Leaves.Count)} searchP95={Percentile(latencies, .95):F1}ms lagP95={Percentile(lags, .95):F0}ms " +
                        $"database={DirectoryBytes(root, "hearth.db*") / 1048576}MiB");
                return Task.CompletedTask;
            });
            var probing = RepeatAsync(TimeSpan.FromSeconds(1), stop.Token, async () =>
            {
                if (site.TakeNewest() is not { } page)
                    return;
                while (!stop.IsCancellationRequested)
                {
                    var result = await client.GetFromJsonAsync<JsonElement>("/api/search?q=" + page.Marker, stop.Token);
                    if (result.GetProperty("total").GetInt32() > 0)
                    {
                        lags.Add(Stopwatch.GetElapsedTime(page.Served).TotalMilliseconds);
                        return;
                    }
                    await Task.Delay(100, stop.Token);
                }
            });

            // Requests start on schedule even when earlier ones are slow, so queueing delay is not hidden.
            var requests = new List<Task>();
            var queryRandom = new Random(7);
            for (int i = 0; !stop.IsCancellationRequested; i++)
            {
                var due = TimeSpan.FromSeconds((double)i / queriesPerSecond) - timer.Elapsed;
                if (due > TimeSpan.Zero)
                    await Task.Delay(due);
                requests.RemoveAll(request => request.IsCompleted);
                requests.Add(SearchAsync(Query(i, queryRandom, vocabulary)));
            }
            await Task.WhenAll([.. requests, sampling, probing]);
            double elapsed = timer.Elapsed.TotalSeconds;

            async Task SearchAsync(string path)
            {
                long started = Stopwatch.GetTimestamp();
                try
                {
                    using var response = await client.GetAsync(path);
                    await response.Content.ReadAsByteArrayAsync();
                    response.EnsureSuccessStatusCode();
                    latencies.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
                catch (HttpRequestException)
                {
                    Interlocked.Increment(ref failures);
                }
            }

            timer.Restart();
            await app.StopAsync();
            Console.WriteLine($"Graceful shutdown: {timer.Elapsed.TotalSeconds:F1} s");
            Console.WriteLine($"Search requests: {latencies.Count}; failed: {failures}; " +
                $"p50/p95/p99 {Percentile(latencies, .5):F1}/{Percentile(latencies, .95):F1}/{Percentile(latencies, .99):F1} ms");
            Console.WriteLine($"Crawl-to-search lag samples: {lags.Count}; " +
                $"p50/p95/p99 {Percentile(lags, .5):F0}/{Percentile(lags, .95):F0}/{Percentile(lags, .99):F0} ms");
            Console.WriteLine($"Crawled pages: {site.ServedCount}; {site.ServedCount / elapsed:F1} pages/s");
            int quarter = Math.Max(1, memory.Count / 4);
            Console.WriteLine($"Working set mean, second quarter: {memory.Skip(quarter).Take(quarter).DefaultIfEmpty().Average():F0} MiB; " +
                $"last quarter: {memory.TakeLast(quarter).DefaultIfEmpty().Average():F0} MiB; maximum: {memory.DefaultIfEmpty().Max():F0} MiB");
            Console.WriteLine($"Maximum queued database operations: {maximumQueued}; maximum pending index changes: {maximumPending}; " +
                $"index failures: {index.Status.Failures}");
            Console.WriteLine($"Database: {DirectoryBytes(root, "hearth.db*") / 1048576} MiB; index: {DirectoryBytes(Path.Combine(root, "index"), "*") / 1048576} MiB");
            if (failures > 0 || index.Status.Failures > 0)
                throw new InvalidOperationException("Requests or index operations failed.");
        }

        VerifyDurability(database.Path, documents, site);
        await VerifyRestartAsync(arguments, database.Path);
    }

    private static async Task SeedAsync(DatabaseOptions options, int count, string[] vocabulary, Random random)
    {
        string Words(int length) => string.Join(' ', Enumerable.Range(0, length)
            .Select(_ => vocabulary[(int)(vocabulary.Length * Math.Pow(random.NextDouble(), 3))]));
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var timer = Stopwatch.StartNew();
        await using var storage = new AsyncDocumentStorage(options);
        var writes = new List<Task>();
        for (int start = 0; start < count; start += options.BatchSize)
        {
            var batch = Enumerable.Range(start, Math.Min(options.BatchSize, count - start)).Select(i =>
            {
                string title = Words(6), body = Words(300);
                // The first 20 documents of each topic are judged: 2 match in the title, 3 repeat the phrase,
                // 5 mention it once and 10 contain only one of its two words.
                if (count >= TopicCount * 20 && i < TopicCount * 20)
                {
                    string topic = $"topic{Letters(i / 20)} subject{Letters(i / 20)}";
                    int place = i % 20;
                    if (place < 2) (title, body) = (topic + " " + title, topic + " " + body);
                    else if (place < 5) body = $"{topic} {Words(20)} {topic} {Words(20)} {topic} {body}";
                    else if (place < 10) body = body + " " + topic;
                    else body = topic.Split(' ')[place % 2] + " " + body;
                }
                string host = $"host{i % 500}.example";
                return new StoredDocument($"doc-{i:D8}", $"https://{host}/{i}{(i % 10 == 0 ? ".pdf" : "")}", host,
                    title, body, "hash", 1, now, now);
            }).ToArray();
            writes.Add(storage.UpsertBatchAsync(batch, CancellationToken.None));
            if (writes.Count == options.WriteWorkers * 2)
            {
                writes.Remove(await Task.WhenAny(writes));
            }
        }
        await Task.WhenAll(writes);
        Console.WriteLine($"Import: {timer.Elapsed.TotalSeconds:F1} s; {count / timer.Elapsed.TotalSeconds:F0} documents/s");
    }

    private static async Task ReportRelevanceAsync(HttpClient client)
    {
        double gain = 0, recall = 0;
        double[] ideal = [3, 3, 2, 2, 2, 1, 1, 1, 1, 1];
        double Discounted(IEnumerable<double> grades) => grades.Select((grade, i) => (Math.Pow(2, grade) - 1) / Math.Log2(i + 2)).Sum();
        for (int topic = 0; topic < TopicCount; topic++)
        {
            var result = await client.GetFromJsonAsync<JsonElement>($"/api/search?q=topic{Letters(topic)}%20subject{Letters(topic)}");
            var grades = result.GetProperty("results").EnumerateArray().Select(hit =>
            {
                string file = new Uri(hit.GetProperty("url").GetString()!).AbsolutePath.Trim('/').Replace(".pdf", "");
                int i = int.Parse(file, CultureInfo.InvariantCulture);
                return i / 20 != topic ? 0d : (i % 20) switch { < 2 => 3d, < 5 => 2d, < 10 => 1d, _ => 0d };
            }).ToArray();
            gain += Discounted(grades) / Discounted(ideal);
            recall += grades.Count(grade => grade > 0) / 10d;
        }
        Console.WriteLine($"Relevance over {TopicCount} synthetic judged queries: NDCG@10 {gain / TopicCount:F3}; recall@10 {recall / TopicCount:F3}");
    }

    private static string Query(int i, Random random, string[] vocabulary)
    {
        string Common() => vocabulary[random.Next(200)];
        string Rare() => vocabulary[random.Next(vocabulary.Length / 2, vocabulary.Length)];
        string query = (i % 8) switch
        {
            0 => Common(),
            1 => Rare(),
            2 => $"{Common()} {Common()}",
            3 => $"{Common()} {Rare()}",
            4 => $"{Common()} site:host{random.Next(500)}.example",
            5 => $"{Common()} filetype:pdf",
            6 => $"\"{Common()} {Common()}\"",
            _ => $"{Common()} -{Common()}"
        };
        return $"/api/search?q={Uri.EscapeDataString(query)}{(i % 16 == 0 ? "&type=images" : "")}";
    }

    private static void VerifyDurability(string path, int seeded, SyntheticSite site)
    {
        using var connection = DatabaseConnection.Open(path);
        long Scalar(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(command.ExecuteScalar());
        }

        long leased = Scalar("SELECT COUNT(*) FROM crawl_frontier WHERE status = 'leased'");
        long accepted = Scalar("SELECT accepted_urls FROM crawl_jobs WHERE id = 'mixed'");
        long frontier = Scalar("SELECT COUNT(*) FROM crawl_frontier");
        long failed = Scalar("SELECT COUNT(*) FROM crawl_frontier WHERE status = 'failed'");
        long stored = Scalar("SELECT COUNT(*) FROM documents") - seeded;
        long missingEvents = Scalar("SELECT COUNT(*) FROM documents d WHERE NOT EXISTS (SELECT 1 FROM index_changes c WHERE c.document_id = d.id AND c.document_version = d.version)");
        Console.WriteLine($"After shutdown: leased={leased} accepted={accepted} frontier={frontier} failed={failed} stored={stored} missingEvents={missingEvents}");
        // Fetches cancelled by shutdown were served but are released for another attempt instead of being stored.
        if (leased != 0 || accepted != frontier || failed != 0 || missingEvents != 0 ||
            stored > site.ServedCount || stored < site.ServedCount - new CrawlingOptions().GlobalFetchConcurrency)
            throw new InvalidOperationException("Durable state is inconsistent after shutdown.");
    }

    private static async Task VerifyRestartAsync(string[] arguments, string path)
    {
        // Pause the job so that only work accepted before shutdown is replayed.
        await using (var frontier = new AsyncCrawlFrontier(new DatabaseOptions { Path = path }, new CrawlingOptions(), TimeProvider.System))
            await frontier.PauseJobAsync("mixed", CancellationToken.None);
        var timer = Stopwatch.StartNew();
        await using var app = HearthSearch.Api.Program.BuildApplication(arguments);
        await app.StartAsync();
        double started = timer.Elapsed.TotalSeconds;
        await DrainAsync(app.Services.GetRequiredService<IndexWorker>());
        int indexed = app.Services.GetRequiredService<LuceneSearcherSource>().Current.Search(searcher => searcher.IndexReader.NumDocs);
        await app.StopAsync();
        using var connection = DatabaseConnection.Open(path);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM documents";
        long stored = Convert.ToInt64(command.ExecuteScalar());
        Console.WriteLine($"Restart: ready in {started:F1} s, drained in {timer.Elapsed.TotalSeconds:F1} s; stored={stored} indexed={indexed}");
        if (stored != indexed)
            throw new InvalidOperationException("The index does not match the database after restart.");
    }

    private static async Task DrainAsync(IndexWorker worker)
    {
        // The initial status also reports no pending work, so wait for the first completed pass.
        while (worker.Status is { Checkpoint: 0 } or { Rebuilding: true } or { Pending: > 0 })
            await Task.Delay(50);
        await Task.Delay(1500);
    }

    private static async Task RepeatAsync(TimeSpan interval, CancellationToken token, Func<Task> action)
    {
        try
        {
            while (true)
            {
                await Task.Delay(interval, token);
                await action();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private static double Percentile(IEnumerable<double> values, double percentile)
    {
        double[] sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : sorted[(int)Math.Ceiling(sorted.Length * percentile) - 1];
    }

    private static long DirectoryBytes(string path, string pattern) =>
        new DirectoryInfo(path).EnumerateFiles(pattern, SearchOption.AllDirectories).Sum(file => file.Exists ? file.Length : 0);

    private static string Letters(int value) => $"{(char)('a' + value / 26)}{(char)('a' + value % 26)}";

    private static string RandomWord(Random random) =>
        string.Concat(Enumerable.Range(0, random.Next(4, 10)).Select(_ => (char)('a' + random.Next(26))));
}
