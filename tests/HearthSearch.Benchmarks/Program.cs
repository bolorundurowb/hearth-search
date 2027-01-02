using System.Diagnostics;
using System.Runtime.InteropServices;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Persistence;
using HearthSearch.Infrastructure.Persistence;

if (args.SequenceEqual(new[] { "--index" }))
{
    IndexBenchmark.Run();
    return;
}

if (args is ["--quality"])
{
    await QualityBenchmark.RunAsync();
    return;
}

if (args is ["--analytics"])
{
    await AnalyticsBenchmark.RunAsync();
    return;
}

if (args is ["--next-words"])
{
    NextWordBenchmark.Run();
    return;
}

if (args is ["--recency", .. var recencyOutput] && recencyOutput.Length <= 1)
{
    RecencyBenchmark.Run(recencyOutput.FirstOrDefault());
    return;
}

if (args is ["--suggestions"])
{
    SuggestionBenchmark.Run();
    return;
}

if (args is ["--search"])
{
    await SearchBenchmark.RunAsync();
    return;
}

if (args is ["--mixed", var documentCount, var minutes, var queriesPerSecond, var hostCount])
{
    await MixedBenchmark.RunAsync(int.Parse(documentCount), double.Parse(minutes, System.Globalization.CultureInfo.InvariantCulture),
        int.Parse(queriesPerSecond), int.Parse(hostCount));
    return;
}

const int batchCount = 160;
const int batchSize = 100;
int writers = args is ["--writers", var writerCount] ? int.Parse(writerCount) : new DatabaseOptions().WriteWorkers;
var directory = Directory.CreateTempSubdirectory("hearth-benchmark-");
try
{
    if (args is ["frontier"])
    {
        await FrontierBenchmark.RunAsync(Path.Combine(directory.FullName, "hearth.db"));
        return;
    }

    var options = new DatabaseOptions { Path = Path.Combine(directory.FullName, "hearth.db"), WriteWorkers = writers };
    SchemaMigrator.Migrate(options.Path);
    await using var storage = new AsyncDocumentStorage(options);
    var body = new string('x', 1024);
    var latencies = new double[batchCount];
    var timer = Stopwatch.StartNew();
    await Task.WhenAll(Enumerable.Range(0, writers).Select(async worker =>
    {
        for (int batch = worker; batch < batchCount; batch += writers)
        {
            var documents = Enumerable.Range(batch * batchSize, batchSize)
                .Select(i => new StoredDocument($"doc-{i}", $"https://example.org/{i}", "example.org",
                    "Title", body, "hash", 1, 100, 100)).ToArray();
            var start = Stopwatch.GetTimestamp();
            int written = await storage.UpsertBatchAsync(documents, CancellationToken.None);
            if (written != batchSize)
                throw new InvalidOperationException("Unexpected batch result.");
            latencies[batch] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
    }));
    timer.Stop();

    using var connection = DatabaseConnection.Open(options.Path);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COUNT(*) FROM documents d JOIN index_changes i ON d.id=i.document_id AND d.version=i.document_version";
    long pairs = Convert.ToInt64(command.ExecuteScalar());
    if (pairs != batchCount * batchSize)
        throw new InvalidOperationException("Document/outbox count mismatch.");

    Array.Sort(latencies);
    double Percentile(double p) => latencies[(int)Math.Ceiling(latencies.Length * p) - 1];
    Console.WriteLine($"{RuntimeInformation.FrameworkDescription}; {RuntimeInformation.OSDescription}; " +
        $"{RuntimeInformation.ProcessArchitecture}; {Environment.ProcessorCount} logical processors");
    Console.WriteLine($"{pairs} document/outbox pairs; {writers} writers; {batchSize} rows per batch; 1 KiB bodies.");
    Console.WriteLine($"Elapsed {timer.Elapsed.TotalSeconds:F3}s; {pairs / timer.Elapsed.TotalSeconds:F1} documents/s");
    Console.WriteLine($"Batch latency p50/p95/p99: {Percentile(.50):F2}/{Percentile(.95):F2}/{Percentile(.99):F2} ms");
    Console.WriteLine($"Private process bytes: {Process.GetCurrentProcess().PrivateMemorySize64}");
}
finally
{
    directory.Delete(recursive: true);
}
