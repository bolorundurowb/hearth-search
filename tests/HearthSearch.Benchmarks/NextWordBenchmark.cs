using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using HearthSearch.Api;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Indexing;
using HearthSearch.Search;
using Lucene.Net.Analysis;

// Measures next-word accuracy on real text that was held out of the counts, then latency and memory on a larger index.
internal static class NextWordBenchmark
{
    private const int DocumentCount = 10_000;
    private const int Samples = 500;
    private static PhraseIndex? held;

    public static void Run()
    {
        Console.WriteLine($"{RuntimeInformation.FrameworkDescription}; {RuntimeInformation.OSDescription}; " +
            $"{RuntimeInformation.ProcessArchitecture}; {Environment.ProcessorCount} logical processors");
        var directory = Directory.CreateTempSubdirectory("hearth-next-word-benchmark-");
        try
        {
            using var source = new LuceneSearcherSource(new IndexingOptions { Path = directory.FullName });
            MeasureAccuracy(source.Analyzer);
            MeasureCost(source);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void MeasureAccuracy(Analyzer analyzer)
    {
        // Each section of the project documentation is one page. Every fifth section is held out.
        string[] sections = Directory.GetFiles("docs", "*.md", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .SelectMany(file => Regex.Split(Regex.Replace(File.ReadAllText(file), "```.*?```", "", RegexOptions.Singleline), "^#+ ", RegexOptions.Multiline))
            .Where(section => section.Length > 100)
            .ToArray();
        string[] training = sections.Where((_, i) => i % 5 != 0).ToArray();
        string[] heldOut = sections.Where((_, i) => i % 5 == 0).ToArray();
        var counter = new PhraseCounter(analyzer);
        foreach (string section in training)
            counter.AddPage([section]);
        var index = counter.ToIndex();
        string[] popular = training.SelectMany(section => TextAnalysis.Terms(analyzer, section).Distinct())
            .CountBy(word => word).OrderByDescending(word => word.Value).ThenBy(word => word.Key, StringComparer.Ordinal)
            .Take(8).Select(word => word.Key).ToArray();

        var methods = new (string Name, Func<string[], string[]> Predict)[]
        {
            ("Most frequent words", _ => popular),
            ("One word of context", context => Words(index, context[1..])),
            ("Two words with fallback", context => Words(index, context)),
        };
        Console.WriteLine($"\n{training.Length} training and {heldOut.Length} held-out sections; {index.Count} retained phrases");
        foreach (var (name, predict) in methods)
        {
            int total = 0, covered = 0, first = 0, three = 0, eight = 0;
            foreach (string clause in heldOut.SelectMany(section => Regex.Split(section, @"[^\w\s'’-]+")))
            {
                string[] words = TextAnalysis.Terms(analyzer, clause);
                for (int i = 2; i < words.Length; i++)
                {
                    int rank = Array.IndexOf(predict([words[i - 2], words[i - 1]]) is var found ? found : [], words[i]);
                    total++;
                    covered += found.Length > 0 ? 1 : 0;
                    first += rank == 0 ? 1 : 0;
                    three += rank is >= 0 and < 3 ? 1 : 0;
                    eight += rank >= 0 ? 1 : 0;
                }
            }

            double Share(int count) => (double)count / total;
            Console.WriteLine($"{name}: {total} words; coverage {Share(covered):P1}; " +
                $"top one {Share(first):P1}; top three {Share(three):P1}; top eight {Share(eight):P1}");
        }

        static string[] Words(PhraseIndex index, string[] context) =>
            index.Next(context, "").Take(8).Select(next => next.Word).ToArray();
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void Hold(LuceneSearcherSource source) => held = PhraseIndex.Build(source, DocumentCount).Index;

    // Dropping the index shows what it held, without counting buffers that the build left behind. The build runs in
    // its own method so that no stack slot keeps the index alive.
    private static long MeasureRetained(LuceneSearcherSource source)
    {
        Hold(source);
        long with = GC.GetTotalMemory(forceFullCollection: true);
        held = null;
        return with - GC.GetTotalMemory(forceFullCollection: true);
    }

    private static void MeasureCost(LuceneSearcherSource source)
    {
        var random = new Random(42);
        string[] vocabulary = Enumerable.Range(0, 20_000).Select(_ => string.Concat(
            Enumerable.Range(0, random.Next(4, 10)).Select(_ => (char)('a' + random.Next(26))))).Distinct().ToArray();
        string Word() => vocabulary[(int)(vocabulary.Length * Math.Pow(random.NextDouble(), 3))];
        string Words(int count) => string.Join(' ', Enumerable.Range(0, count).Select(_ => Word()));
        for (int i = 0; i < DocumentCount; i++)
        {
            source.Current.Upsert(new IndexedDocument($"doc-{i:D6}", 1, $"https://host{i % 500}.example/{i}",
                Words(6), Words(300), [Words(4)], "en", i, 0, []));
        }

        source.Current.Commit();
        source.Current.Refresh();

        PhraseIndex.Build(source, 500);
        var builds = new double[3];
        PhraseIndex? index = null;
        long retained = 0;
        long allocated = 0;
        for (int i = 0; i < builds.Length; i++)
        {
            GC.Collect();
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            long started = Stopwatch.GetTimestamp();
            index = PhraseIndex.Build(source, DocumentCount).Index;
            builds[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        }

        retained = MeasureRetained(source);
        Array.Sort(builds);
        Console.WriteLine($"\n{DocumentCount} synthetic documents of about 300 words; {index!.Count} retained phrases");
        Console.WriteLine($"Build: median {builds[1]:F0} ms, slowest {builds[2]:F0} ms of {builds.Length}; " +
            $"{retained / 1024.0:F0} KiB retained; {allocated / 1048576.0:F0} MiB allocated while building");

        var provider = new AutocompleteProvider(source.Analyzer, new SafeSearchPolicy(source.Analyzer, new SearchOptions()));
        source.Search((searcher, _) =>
        {
            var suggestions = SuggestionIndex.Build(searcher.IndexReader, AutocompleteProvider.VocabularyFields,
                new SearchOptions().SuggestionVocabularyLimit, CancellationToken.None);
            string[] completed = Enumerable.Range(0, Samples).Select(_ => Words(2) + " ").ToArray();
            string[] partial = Enumerable.Range(0, Samples).Select(_ => $"{Words(2)} {Word()[..2]}").ToArray();
            foreach (var (name, queries) in new[] { ("After a space", completed), ("Partial word", partial) })
            {
                foreach (bool enabled in new[] { false, true })
                {
                    var times = new double[Samples];
                    int found = 0;
                    for (int i = -100; i < Samples; i++)
                    {
                        long started = Stopwatch.GetTimestamp();
                        var result = provider.Suggest(searcher, suggestions, enabled ? index : null,
                            queries[Math.Max(i, 0)], [], safe: true, CancellationToken.None);
                        if (i < 0)
                            continue;
                        times[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                        found += result.Count;
                    }

                    Array.Sort(times);
                    Console.WriteLine($"{name}, next words {(enabled ? "on" : "off")}: p50/p95/p99 " +
                        $"{times[Samples / 2]:F3}/{times[(int)(Samples * .95)]:F3}/{times[(int)(Samples * .99)]:F3} ms; " +
                        $"{(double)found / Samples:F1} suggestions on average");
                }
            }

            return true;
        }, CancellationToken.None);
    }
}
