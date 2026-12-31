using System.Diagnostics;
using System.Runtime.InteropServices;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Indexing;
using HearthSearch.Indexing.Lucene;
using Lucene.Net.Index;
using Lucene.Net.Search;

internal static class IndexBenchmark
{
    public static void Run()
    {
        const int count = 10_000;
        const int queries = 500;
        var directory = Directory.CreateTempSubdirectory("hearth-index-benchmark-");
        try
        {
            using var index = new LuceneIndex(new IndexingOptions { Path = directory.FullName });
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < count; i++)
            {
                string id = $"doc-{i:D6}";
                index.Upsert(new IndexedDocument(id, 1, $"https://example.org/{id}",
                    $"Topic {i % 100}", $"Hearth Search content about topic{i % 100}. " + new string('x', 900),
                    ["Overview"], "en", i, 0.5, []));
            }
            index.Commit();
            index.Refresh();
            timer.Stop();
            double ingestionSeconds = timer.Elapsed.TotalSeconds;
            var total = index.Search(searcher => searcher.Search(new MatchAllDocsQuery(), 1).TotalHits);
            if (total != count)
                throw new InvalidOperationException("Index document count mismatch.");

            var latencies = new double[queries];
            for (int i = 0; i < queries; i++)
            {
                var query = new TermQuery(new Term(IndexSchema.Body, $"topic{i % 100}"));
                long started = Stopwatch.GetTimestamp();
                int hits = index.Search(searcher => searcher.Search(query, 10).TotalHits);
                if (hits != count / 100)
                    throw new InvalidOperationException("Search result count mismatch.");
                latencies[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }

            Array.Sort(latencies);
            double Percentile(double p) => latencies[(int)Math.Ceiling(latencies.Length * p) - 1];
            long bytes = directory.EnumerateFiles().Sum(file => file.Length);
            Console.WriteLine($"{RuntimeInformation.FrameworkDescription}; {RuntimeInformation.OSDescription}; " +
                $"{RuntimeInformation.ProcessArchitecture}; {Environment.ProcessorCount} logical processors");
            Console.WriteLine($"{count} documents, commit and refresh: {ingestionSeconds:F3}s; {count / ingestionSeconds:F1} documents/s");
            Console.WriteLine($"{queries} top-10 queries; p50/p95/p99 {Percentile(.50):F3}/{Percentile(.95):F3}/{Percentile(.99):F3} ms");
            Console.WriteLine($"Index bytes: {bytes}; private process bytes: {Process.GetCurrentProcess().PrivateMemorySize64}");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
