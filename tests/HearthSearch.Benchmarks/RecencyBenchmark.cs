using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using HearthSearch.Api;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Indexing;
using HearthSearch.Search;

// Compares static page counts with time-decayed ones on dated synthetic pages, then measures the cost of decay.
// An output path also saves suggestions for simulated people, which web/tests/suggestion-ranking.mjs reads.
internal static class RecencyBenchmark
{
    private const int PageCount = 10_000;
    private const int HistoryDays = 1095;
    private const int ContextsPerKind = 30;
    private const int SteadyWords = 12;
    private const int PhrasesPerPage = 8;
    private const int Samples = 500;

    private static readonly DateTimeOffset Now = new(2027, 1, 2, 0, 0, 0, TimeSpan.Zero);

    // The extra word of each kind takes half of the mentions between two ages in days.
    private static readonly (string Name, double From, double To)[] Kinds =
    [
        ("Evergreen", 0, 0),
        ("Trending for 21 days", 21, 0),
        ("Faded 300 days ago", 700, 300),
        ("Ten-day burst, ended 30 days ago", 40, 30),
    ];

    public static void Run(string? output)
    {
        Console.WriteLine($"{RuntimeInformation.FrameworkDescription}; {RuntimeInformation.OSDescription}; " +
            $"{RuntimeInformation.ProcessArchitecture}; {Environment.ProcessorCount} logical processors");
        CompareQuality();
        var directory = Directory.CreateTempSubdirectory("hearth-recency-benchmark-");
        try
        {
            using var source = new LuceneSearcherSource(new IndexingOptions { Path = directory.FullName });
            MeasureCost(source);
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        if (output is not null)
            SavePeople(output);
    }

    private static void CompareQuality()
    {
        var directory = Directory.CreateTempSubdirectory("hearth-recency-quality-");
        try
        {
            using var source = new LuceneSearcherSource(new IndexingOptions { Path = directory.FullName });
            var corpora = Enumerable.Range(1, 5).Select(seed => Pages(new Random(seed))).ToArray();
            var variants = new List<(string Name, PopularityDecay Decay)> { ("Static", PopularityDecay.None) };
            foreach (double halfLife in new[] { 14.0, 30, 90, 365 })
            {
                foreach (double minimum in new[] { 0, 0.02, 0.25 })
                    variants.Add(($"{halfLife}-day half-life, minimum {minimum}", new PopularityDecay(halfLife, Now, minimum)));
            }

            Console.WriteLine($"\n{PageCount} pages over {HistoryDays} days; {corpora.Length} random corpora");
            Console.WriteLine("Share of current mentions covered by the first / first three next words, relative to the best possible");
            Console.WriteLine("Weighting | " + string.Join(" | ", Kinds.Select(kind => kind.Name)) + " | Mean of first three");
            foreach (var (name, decay) in variants)
            {
                double[] first = new double[Kinds.Length];
                double[] three = new double[Kinds.Length];
                foreach (var pages in corpora)
                {
                    var counter = new PhraseCounter(source.Analyzer);
                    foreach (var (text, updatedAt) in pages)
                        counter.AddPage([text], decay.Weight(updatedAt));
                    var index = counter.ToIndex();
                    for (int kind = 0; kind < Kinds.Length; kind++)
                    {
                        for (int i = 0; i < ContextsPerKind; i++)
                        {
                            var current = Shares(kind, age: 0);
                            var found = index.Next([Context(kind, i)], "").Take(3)
                                .Select(next => current[Array.IndexOf(Continuations, next.Word)]).ToArray();
                            double[] best = current.OrderDescending().ToArray();
                            first[kind] += found[0] / best[0];
                            three[kind] += found.Sum() / best.Take(3).Sum();
                        }
                    }
                }

                double total = corpora.Length * ContextsPerKind;
                Console.WriteLine($"{name} | " + string.Join(" | ", Kinds.Select((_, kind) =>
                    $"{first[kind] / total:P1} / {three[kind] / total:P1}")) + $" | {three.Average() / total:P1}");
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static readonly string[] Continuations =
        [.. Enumerable.Range(0, SteadyWords).Select(i => $"{(char)('a' + i % 4)}steady{(char)('a' + i)}"), "bextra"];

    private static string Context(int kind, int i) => $"topic{(char)('a' + kind)}{(char)('a' + i / 26)}{(char)('a' + i % 26)}";

    // Steady words follow a Zipf distribution.
    private static double[] Shares(int kind, double age)
    {
        double total = Enumerable.Range(1, SteadyWords).Sum(rank => 1.0 / rank);
        bool active = age < Kinds[kind].From && age >= Kinds[kind].To;
        return [.. Enumerable.Range(1, SteadyWords).Select(rank => (active ? 0.5 : 1) / rank / total), active ? 0.5 : 0];
    }

    private static (string Text, long UpdatedAt)[] Pages(Random random) => Enumerable.Range(0, PageCount).Select(_ =>
    {
        double age = random.NextDouble() * HistoryDays;
        string text = string.Join(". ", Enumerable.Range(0, PhrasesPerPage).Select(_ =>
        {
            int kind = random.Next(Kinds.Length);
            return $"{Context(kind, random.Next(ContextsPerKind))} {Continuations[Pick(Shares(kind, age), random)]}";
        }));
        return (text, Now.AddDays(-age).ToUnixTimeMilliseconds());
    }).ToArray();

    private static int Pick(double[] shares, Random random)
    {
        double target = random.NextDouble() * shares.Sum();
        for (int i = 0; i < shares.Length; i++)
        {
            if ((target -= shares[i]) < 0)
                return i;
        }

        return 0;
    }

    private static void MeasureCost(LuceneSearcherSource source)
    {
        var random = new Random(42);
        string[] vocabulary = Enumerable.Range(0, 20_000).Select(_ => string.Concat(
            Enumerable.Range(0, random.Next(4, 10)).Select(_ => (char)('a' + random.Next(26))))).Distinct().ToArray();
        string Word() => vocabulary[(int)(vocabulary.Length * Math.Pow(random.NextDouble(), 3))];
        string Words(int count) => string.Join(' ', Enumerable.Range(0, count).Select(_ => Word()));
        for (int i = 0; i < PageCount; i++)
        {
            source.Current.Upsert(new IndexedDocument($"doc-{i:D6}", 1, $"https://host{i % 500}.example/{i}", Words(6),
                Words(300), [Words(4)], "en", Now.AddDays(-random.NextDouble() * HistoryDays).ToUnixTimeMilliseconds(), 0, []));
        }

        source.Current.Commit();
        source.Current.Refresh();

        string[] completed = Enumerable.Range(0, Samples).Select(_ => Words(2) + " ").ToArray();
        string[] partial = Enumerable.Range(0, Samples).Select(_ => $"{Words(2)} {Word()[..2]}").ToArray();
        var provider = new AutocompleteProvider(source.Analyzer, new SafeSearchPolicy(source.Analyzer, new SearchOptions()));
        var weightings = new[] { ("Static", PopularityDecay.None), ("Decayed", new PopularityDecay(30, Now)) };
        Console.WriteLine($"\n{PageCount} synthetic documents of about 300 words; {Samples} lookups in each row");

        // Alternating the two weightings keeps warm-up and background load from favouring either one.
        const int builds = 5;
        var buildTimes = weightings.Select(_ => new double[builds]).ToArray();
        var indexes = weightings.Select(weighting => PhraseIndex.Build(source, PageCount, weighting.Item2).Index).ToArray();
        long[] allocated = new long[weightings.Length];
        for (int i = 0; i < builds; i++)
        {
            for (int w = 0; w < weightings.Length; w++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                long started = Stopwatch.GetTimestamp();
                indexes[w] = PhraseIndex.Build(source, PageCount, weightings[w].Item2).Index;
                buildTimes[w][i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                allocated[w] = GC.GetAllocatedBytesForCurrentThread() - before;
            }
        }

        for (int w = 0; w < weightings.Length; w++)
        {
            Console.WriteLine($"{weightings[w].Item1}: median build {buildTimes[w].Order().ElementAt(builds / 2):F0} ms, " +
                $"{allocated[w] / 1048576.0:F0} MiB allocated, {indexes[w].Count} phrases");
        }

        source.Search((searcher, _) =>
        {
            var words = SuggestionIndex.Build(searcher.IndexReader, AutocompleteProvider.VocabularyFields, 250_000, CancellationToken.None);
            foreach (var (input, queries) in new[] { ("After a space", completed), ("Partial word", partial) })
            {
                var times = weightings.Select(_ => new double[Samples]).ToArray();
                for (int i = -100; i < Samples; i++)
                {
                    for (int turn = 0; turn < weightings.Length; turn++)
                    {
                        // The second lookup of a query finds warm caches, so the order changes each time.
                        int w = (turn + i + 100) % weightings.Length;
                        long started = Stopwatch.GetTimestamp();
                        provider.Suggest(searcher, words, indexes[w], queries[Math.Max(i, 0)], [], safe: true, CancellationToken.None);
                        if (i >= 0)
                            times[w][i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    }
                }

                for (int w = 0; w < weightings.Length; w++)
                {
                    Array.Sort(times[w]);
                    Console.WriteLine($"{input}, {weightings[w].Item1}: p50/p95 " +
                        $"{times[w][Samples / 2]:F3}/{times[w][(int)(Samples * .95)]:F3} ms");
                }
            }

            return true;
        }, CancellationToken.None);
    }

    // Each person has ten habitual searches and a list of their latest twenty. The next search repeats a habit or is new.
    private static void SavePeople(string output)
    {
        var directory = Directory.CreateTempSubdirectory("hearth-recency-people-");
        try
        {
            using var source = new LuceneSearcherSource(new IndexingOptions { Path = directory.FullName });
            var random = new Random(7);
            foreach (var (page, i) in Pages(random).Select((page, i) => (page, i)))
            {
                source.Current.Upsert(new IndexedDocument($"doc-{i:D6}", 1, $"https://example.org/{i}", "", page.Text, [],
                    "en", page.UpdatedAt, 0, []));
            }

            source.Current.Commit();
            source.Current.Refresh();
            var decay = new PopularityDecay(30, Now);
            var phrases = PhraseIndex.Build(source, PageCount, decay).Index;
            var provider = new AutocompleteProvider(source.Analyzer, new SafeSearchPolicy(source.Analyzer, new SearchOptions()));
            string Query()
            {
                int kind = random.Next(Kinds.Length);
                return $"{Context(kind, random.Next(ContextsPerKind))} {Continuations[Pick(Shares(kind, 0), random)]}";
            }

            var people = source.Search((searcher, _) =>
            {
                var words = SuggestionIndex.Build(searcher.IndexReader, AutocompleteProvider.VocabularyFields, 250_000,
                    CancellationToken.None);
                return Enumerable.Range(0, 2_000).Select(person =>
                {
                    string[] habits = Enumerable.Range(0, 10).Select(_ => Query()).ToArray();
                    string Habit() => habits[Pick([.. Enumerable.Range(1, habits.Length).Select(rank => 1.0 / rank)], random)];
                    var recent = Enumerable.Range(0, 30)
                        .Select(_ => (Query: random.Next(2) == 0 ? Habit() : Query(), Age: random.NextDouble() * 60))
                        .OrderBy(entry => entry.Age).DistinctBy(entry => entry.Query).Take(20)
                        .Select(entry => new { query = entry.Query, time = Now.AddDays(-entry.Age).ToUnixTimeMilliseconds() }).ToArray();
                    bool repeats = person % 2 == 0;
                    string intended = repeats ? Habit() : Query();
                    string typed = intended[..(intended.IndexOf(' ') + 1 + person / 2 % 2)];
                    return new { typed, intended, recent, suggestions = provider.Suggest(searcher, words, phrases, typed, [], safe: true, CancellationToken.None) };
                }).ToArray();
            }, CancellationToken.None);
            File.WriteAllText(output, JsonSerializer.Serialize(new { now = Now.ToUnixTimeMilliseconds(), people }));
            Console.WriteLine($"\nSaved {people.Length} simulated searches to {output}");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
