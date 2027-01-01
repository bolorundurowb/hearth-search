using System.Diagnostics;
using System.Runtime.InteropServices;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Indexing;
using HearthSearch.Core.Search;
using HearthSearch.Indexing.Lucene;
using HearthSearch.Search;
using Lucene.Net.Analysis;
using Lucene.Net.Search;

internal static class SearchBenchmark
{
    private const int DocumentCount = 10_000;
    private const int Iterations = 500;

    public static async Task RunAsync()
    {
        var directory = Directory.CreateTempSubdirectory("hearth-search-benchmark-");
        try
        {
            using var index = new LuceneIndex(new IndexingOptions { Path = directory.FullName });
            var random = new Random(42);
            string[] vocabulary = Enumerable.Range(0, 20_000).Select(_ => RandomWord(random)).Distinct().ToArray();
            string Word() => vocabulary[(int)(vocabulary.Length * Math.Pow(random.NextDouble(), 3))];
            string Words(int count) => string.Join(' ', Enumerable.Range(0, count).Select(_ => Word()));
            for (int i = 0; i < DocumentCount; i++)
            {
                index.Upsert(new IndexedDocument($"doc-{i:D6}", 1, $"https://host{i % 500}.example/{i}", Words(6), Words(300),
                    [Words(4)], "en", i, 0.5, [new IndexedMedia("image", $"https://host{i % 500}.example/{i}.png", Words(4))]));
            }

            index.Commit();
            index.Refresh();

            var service = new SearchService(new Source(index), new SearchOptions { CacheCapacity = 0 }, TimeProvider.System);
            Console.WriteLine($"{RuntimeInformation.FrameworkDescription}; {RuntimeInformation.OSDescription}; " +
                $"{RuntimeInformation.ProcessArchitecture}; {Environment.ProcessorCount} logical processors");
            Console.WriteLine($"{DocumentCount} documents of about 300 words; {Iterations} sequential uncached requests per row");
            await MeasureAsync("Two words", () => Search(Words(2)));
            await MeasureAsync("Word and site", () => Search($"{Word()} site:host{random.Next(500)}.example"));
            await MeasureAsync("Misspelled word", () => Search(Word() + "q"));
            await MeasureAsync("Images", () => Search(Word(), SearchType.Images));
            await MeasureAsync("Autocomplete", () => service.SuggestAsync(
                new SuggestionRequest(Word()[..3]), CancellationToken.None));

            var day = new DateOnly(1970, 1, 1);
            await MeasureAsync("Domain, language and date", () => service.SearchAsync(
                new SearchRequest(Word(), Language: "en",
                    Filters: new($"host{random.Next(500)}.example", day, day)), CancellationToken.None));

            Task Search(string query, SearchType type = SearchType.Web) =>
                service.SearchAsync(new SearchRequest(query, type), CancellationToken.None);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task MeasureAsync(string name, Func<Task> operation)
    {
        for (int i = 0; i < 50; i++)
            await operation();
        var latencies = new double[Iterations];
        for (int i = 0; i < Iterations; i++)
        {
            long started = Stopwatch.GetTimestamp();
            await operation();
            latencies[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        Array.Sort(latencies);
        double Percentile(double p) => latencies[(int)Math.Ceiling(latencies.Length * p) - 1];
        Console.WriteLine($"{name}: p50/p95/p99 {Percentile(.50):F3}/{Percentile(.95):F3}/{Percentile(.99):F3} ms");
    }

    private static string RandomWord(Random random) =>
        string.Concat(Enumerable.Range(0, random.Next(4, 10)).Select(_ => (char)('a' + random.Next(26))));

    private sealed class Source(LuceneIndex index) : ISearcherSource
    {
        public Analyzer Analyzer => index.Analyzer;

        public TResult Search<TResult>(Func<IndexSearcher, long, TResult> query, CancellationToken cancellationToken) =>
            index.Search(query, cancellationToken);
    }
}
