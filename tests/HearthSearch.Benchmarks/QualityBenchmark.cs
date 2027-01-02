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
                ("Reranker", new() { IntentRankingEnabled = false, CacheCapacity = 0, ProximityBoost = 0, DomainResultLimit = 0, NearDuplicateDistance = -1 }),
                ("Fixed", new() { CacheCapacity = 0, IntentRankingEnabled = false }),
                ("Adaptive", new() { CacheCapacity = 0 })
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
                    if (group.Key.Split == "held-out" && (metrics.Average(m => m.Ndcg) < .95 || metrics.Average(m => m.Recall) < 1 || metrics.Any(m => m.Zero != 0)))
                        throw new InvalidOperationException($"Held-out relevance regression: {name}/{group.Key.Group}");
                    Console.WriteLine($"{name} {group.Key.Split}/{group.Key.Group}: NDCG@10 {metrics.Average(m => m.Ndcg):F3}; recall@10 {metrics.Average(m => m.Recall):F3}; zero {metrics.Average(m => m.Zero):P0}; p95 {times[(int)Math.Ceiling(times.Count * .95) - 1]:F3} ms");
                }
            }
            await MeasureQualityFeaturesAsync();
            var graph = new LinkGraphSnapshot(["a", "b", "menu", "resource", "external"],
                [new(0, 2), new(0, 3), new(1, 2), new(1, 3), new(4, 3)],
                ["site", "site", "site", "resource", "external"]);
            foreach (var (weight, distinct) in new[] { (1.0, false), (.25, false), (1.0, true), (.25, true) })
            {
                long start = Stopwatch.GetTimestamp();
                var scores = PageRankCalculator.Compute(graph, internalLinkWeight: weight, distinctReferringHosts: distinct);
                var converged = PageRankCalculator.Compute(graph, maxIterations: 500, convergenceTolerance: 1e-10, internalLinkWeight: weight, distinctReferringHosts: distinct);
                var singleSite = PageRankCalculator.Compute(graph with { Hosts = Enumerable.Repeat("site", graph.DocumentIds.Count).ToArray() }, internalLinkWeight: weight, distinctReferringHosts: distinct);
                double error = scores.Zip(converged).Max(pair => Math.Abs(pair.First.Score - pair.Second.Score));
                double judgedGain = scores.OrderByDescending(s => s.Score).Select((s, rank) => Gain(s.DocumentId == "resource" ? 3 : s.DocumentId == "menu" ? 1 : 0, rank)).Sum();
                Console.WriteLine($"Convergence error={error:F8}; single-site menu={singleSite[2].Score:F3}; judged NDCG={judgedGain / new[] { 3, 1 }.Select(Gain).Sum():F3}");
                Console.WriteLine($"PageRank weight={weight} distinct={distinct}: menu={scores[2].Score:F3} resource={scores[3].Score:F3}; {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F3} ms");
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task MeasureQualityFeaturesAsync()
    {
        foreach (bool enriched in new[] { false, true })
        {
            string path = Directory.CreateTempSubdirectory("hearth-quality-paired-").FullName;
            try
            {
                using var source = new LuceneSearcherSource(new IndexingOptions { Path = path });
                var watch = Stopwatch.StartNew();
                const int count = 1000;
                for (int i = 0; i < count; i++)
                {
                    int group = i % 100;
                    string host = i % 10 < 7 ? "dominant.test" : $"host{i % 10}.test";
                    string body = $"garden irrigation reference number {group} " + new string('x', 220);
                    var document = new IndexedDocument($"doc-{i:D4}", 1, $"https://{host}/{i}", "Garden irrigation",
                        body, [], "en", 0, 0, []);
                    if (enriched)
                        document = document with { ContentHash = $"group-{group}", IncomingAnchors = ["watering guide"] };
                    source.Current.Upsert(document);
                }
                source.Current.Commit();
                source.Current.Refresh();
                Console.WriteLine($"Paired index enriched={enriched}: {count / watch.Elapsed.TotalSeconds:F1} docs/s; {Directory.GetFiles(path).Sum(p => new FileInfo(p).Length)} bytes");
                foreach (bool enabled in new[] { false, true })
                {
                    var service = new SearchService(source, new SearchOptions
                    {
                        CacheCapacity = 0, DomainResultLimit = enabled ? 3 : 0,
                        NearDuplicateDistance = enabled ? 3 : -1, ProximityBoost = enabled ? .15f : 0
                    }, TimeProvider.System);
                    SearchResponse result = await service.SearchAsync(new SearchRequest("garden irrigation"), CancellationToken.None);
                    var times = new List<double>();
                    for (int i = 0; i < 100; i++)
                    {
                        long start = Stopwatch.GetTimestamp();
                        result = await service.SearchAsync(new SearchRequest("garden irrigation"), CancellationToken.None);
                        times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    }
                    times.Sort();
                    var hits = result.Results.Cast<WebHit>().ToArray();
                    var anchor = await service.SearchAsync(new SearchRequest("watering guide"), CancellationToken.None);
                    int groups = hits.Select(hit => int.Parse(new Uri(hit.Url).AbsolutePath.TrimStart('/')) % 100).Distinct().Count();
                    double gain = hits.Select((hit, rank) => Gain(new Uri(hit.Url).Host == "dominant.test" ? 2 : 3, rank)).Sum();
                    double ndcg = gain / Enumerable.Repeat(3, 10).Select(Gain).Sum();
                    Console.WriteLine($"Host diversity NDCG@10={ndcg:F3}; duplicates removed={200 - result.Total}");
                    Console.WriteLine($"Paired query enriched={enriched} enabled={enabled}: total={result.Total}; unique groups={groups}; hosts={hits.Select(hit => new Uri(hit.Url).Host).Distinct().Count()}; anchor hits={anchor.Total}; p95={times[94]:F3} ms");
                }
            }
            finally
            {
                Directory.Delete(path, recursive: true);
            }
        }
    }

    private static double Gain(int grade, int rank) => (Math.Pow(2, grade) - 1) / Math.Log2(rank + 2);
}
