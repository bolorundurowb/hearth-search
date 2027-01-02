using System.Diagnostics;
using HearthSearch.Api;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Indexing;
using HearthSearch.Core.Search;
using HearthSearch.Indexing;
using HearthSearch.Search;

internal static class QualityBenchmark
{
    private sealed record Judgement(string Group, string Split, string Query, Dictionary<string, int> Grades);

    public static async Task RunAsync()
    {
        string directory = Directory.CreateTempSubdirectory("hearth-quality-").FullName;
        try
        {
            using var source = new LuceneSearcherSource(new IndexingOptions { Path = directory });
            string root = Path.Combine("tests", "HearthSearch.Benchmarks", "corpus", "v1");
            long updatedAt = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            var timer = Stopwatch.StartNew();
            foreach (string file in Directory.GetFiles(root, "*.md").Order(StringComparer.Ordinal))
            {
                string id = Path.GetFileNameWithoutExtension(file);
                string body = File.ReadAllText(file);
                string title = File.ReadLines(file).First().TrimStart('#', ' ');
                source.Current.Upsert(new IndexedDocument(id, 1, $"https://docs.example/{id}", title, body,
                    [], "en", updatedAt, 0, []));
            }
            source.Current.Commit();
            source.Current.Refresh();
            Console.WriteLine($"Indexed corpus in {timer.Elapsed.TotalMilliseconds:F1} ms; {Directory.GetFiles(directory).Sum(p => new FileInfo(p).Length)} bytes");
            var judgements = System.Text.Json.JsonSerializer.Deserialize<Judgement[]>(File.ReadAllText(Path.Combine(root, "judgements.json")))!;
            foreach (var (name, options) in new (string, SearchOptions)[]
            {
                ("BM25", new() { TextWeight = 1, AuthorityWeight = 0, FreshnessWeight = 0, CacheCapacity = 0, ProximityBoost = 0, DomainResultLimit = 0, NearDuplicateDistance = -1 }),
                ("Reranker", new() { CacheCapacity = 0, ProximityBoost = 0, DomainResultLimit = 0, NearDuplicateDistance = -1 }),
                ("Quality", new() { CacheCapacity = 0 })
            })
            {
                var service = new SearchService(source, options, TimeProvider.System);
                foreach (var group in judgements.GroupBy(j => (j.Split, j.Group)))
                {
                    var metrics = new List<(double Ndcg, double Recall, int Zero)>();
                    var times = new List<double>();
                    foreach (var judgement in group)
                    {
                        SearchResponse response = await service.SearchAsync(new SearchRequest(judgement.Query), CancellationToken.None);
                        for (int i = 0; i < 30; i++)
                        {
                            long start = Stopwatch.GetTimestamp();
                            response = await service.SearchAsync(new SearchRequest(judgement.Query), CancellationToken.None);
                            times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                        }
                        var ids = response.Results.Cast<WebHit>().Select(hit => new Uri(hit.Url).AbsolutePath.TrimStart('/')).ToArray();
                        double gain = ids.Select((id, i) => Gain(judgement.Grades.GetValueOrDefault(id), i)).Sum();
                        double ideal = judgement.Grades.Values.OrderDescending().Take(10).Select(Gain).Sum();
                        metrics.Add((gain / ideal, (double)ids.Count(judgement.Grades.ContainsKey) / judgement.Grades.Count, ids.Length == 0 ? 1 : 0));
                    }
                    times.Sort();
                    Console.WriteLine($"{name} {group.Key.Split}/{group.Key.Group}: NDCG@10 {metrics.Average(m => m.Ndcg):F3}; recall@10 {metrics.Average(m => m.Recall):F3}; zero {metrics.Average(m => m.Zero):P0}; p95 {times[(int)Math.Ceiling(times.Count * .95) - 1]:F3} ms");
                }
            }
            var graph = new LinkGraphSnapshot(["a", "b", "menu", "resource", "external"],
                [new(0, 2), new(0, 3), new(1, 2), new(1, 3), new(4, 3)],
                ["site", "site", "site", "resource", "external"]);
            foreach (var (weight, distinct) in new[] { (1.0, false), (.25, false), (1.0, true), (.25, true) })
            {
                long start = Stopwatch.GetTimestamp();
                var scores = PageRankCalculator.Compute(graph, internalLinkWeight: weight, distinctReferringHosts: distinct);
                Console.WriteLine($"PageRank weight={weight} distinct={distinct}: menu={scores[2].Score:F3} resource={scores[3].Score:F3}; {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F3} ms");
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static double Gain(int grade, int rank) => (Math.Pow(2, grade) - 1) / Math.Log2(rank + 2);
}
