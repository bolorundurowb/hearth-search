using System.Diagnostics;
using System.Runtime.InteropServices;
using HearthSearch.Api;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Indexing;
using HearthSearch.Search;
using Lucene.Net.Index;

// Compares the weighted suggestion index with the alphabetical vocabulary scan on the same Lucene snapshot.
internal static class SuggestionBenchmark
{
    private const int DocumentCount = 10_000;
    private const int Samples = 500;
    private const int Suggestions = AutocompleteProvider.MaximumSuggestions;

    public static void Run()
    {
        Console.WriteLine($"{RuntimeInformation.FrameworkDescription}; {RuntimeInformation.OSDescription}; " +
            $"{RuntimeInformation.ProcessArchitecture}; {Environment.ProcessorCount} logical processors");
        foreach (int vocabularySize in new[] { 20_000, 200_000 })
            Measure(vocabularySize);
    }

    private static void Measure(int vocabularySize)
    {
        var directory = Directory.CreateTempSubdirectory("hearth-suggestion-benchmark-");
        try
        {
            using var source = new LuceneSearcherSource(new IndexingOptions { Path = directory.FullName });
            var random = new Random(42);
            string[] vocabulary = Enumerable.Range(0, vocabularySize * 2).Select(_ => RandomWord(random))
                .Distinct().Take(vocabularySize).ToArray();
            string Word() => vocabulary[(int)(vocabulary.Length * Math.Pow(random.NextDouble(), 3))];
            string Words(int count) => string.Join(' ', Enumerable.Range(0, count).Select(_ => Word()));
            for (int i = 0; i < DocumentCount; i++)
            {
                source.Current.Upsert(new IndexedDocument($"doc-{i:D6}", 1, $"https://host{i % 500}.example/{i}",
                    Words(6), Words(300), [Words(4)], "en", i, 0, []));
            }

            source.Current.Commit();
            source.Current.Refresh();
            source.Search((searcher, _) => Compare(searcher, source, random), CancellationToken.None);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static bool Compare(Lucene.Net.Search.IndexSearcher searcher, LuceneSearcherSource source, Random random)
    {
        var reader = searcher.IndexReader;
        string[] fields = AutocompleteProvider.VocabularyFields;
        int limit = new SearchOptions().SuggestionVocabularyLimit;

        var builds = new double[5];
        long allocated = 0;
        SuggestionIndex index = SuggestionIndex.Build(reader, fields, limit, CancellationToken.None);
        for (int i = 0; i < builds.Length; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            long started = Stopwatch.GetTimestamp();
            index = SuggestionIndex.Build(reader, fields, limit, CancellationToken.None);
            builds[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Array.Sort(builds);
        Console.WriteLine($"\n{DocumentCount} documents; {index.Count} distinct words; {reader.Leaves.Count} segments");
        Console.WriteLine($"Build: median {builds[2]:F1} ms, slowest {builds[^1]:F1} ms of {builds.Length}; " +
            $"{index.SizeInBytes / 1024.0:F0} KiB retained; {allocated / 1048576.0:F1} MiB allocated while building");

        // The exhaustive ranking is the reference for both methods.
        var terms = index.Complete("", index.Count);
        // Typed words follow document frequency, as popular words are typed more often.
        long total = terms.Sum(term => (long)term.Weight);
        string Typed(int minimumLength)
        {
            while (true)
            {
                long target = random.NextInt64(total);
                string word = terms.First(term => (target -= term.Weight) < 0).Term;
                if (word.Length >= minimumLength)
                    return word;
            }
        }

        var safeSearch = new SafeSearchPolicy(source.Analyzer, new SearchOptions());
        var provider = new AutocompleteProvider(source.Analyzer, safeSearch);
        Console.WriteLine("Prefix | scan quality | weighted quality | scan p50/p95 ms | weighted p50/p95 ms");
        foreach (int length in new[] { 1, 2, 3, 4 })
        {
            string[] prefixes = Enumerable.Range(0, Samples).Select(_ => Typed(length)[..length]).ToArray();
            Report($"{length} letters, top-eight coverage", prefixes, (prefix, found) =>
            {
                string[] expected = terms.Where(term => term.Term.StartsWith(prefix, StringComparison.Ordinal) && term.Term != prefix)
                    .Take(Suggestions).Select(term => term.Term).ToArray();
                return expected.Length == 0 ? 1 : (double)expected.Count(found.Contains) / expected.Length;
            });
        }

        foreach (int length in new[] { 4, 6 })
        {
            var intended = new Dictionary<string, string>();
            while (intended.Count < Samples)
            {
                string word = Typed(length + 1);
                intended[Misspell(word[..length], random)] = word;
            }

            Report($"{length} letters misspelt, intended word found", intended.Keys.ToArray(),
                (prefix, found) => found.Contains(intended[prefix]) ? 1 : 0);
        }

        return true;

        void Report(string name, string[] prefixes, Func<string, IReadOnlyList<string>, double> score)
        {
            var scan = Time(null);
            var weighted = Time(index);
            Console.WriteLine($"{name} | {scan.Quality:P1} | {weighted.Quality:P1} | " +
                $"{scan.P50:F3}/{scan.P95:F3} | {weighted.P50:F3}/{weighted.P95:F3}");

            (double Quality, double P50, double P95) Time(SuggestionIndex? suggestions)
            {
                // The first word matches nothing, so titles do not hide the vocabulary completions.
                const string context = "qqqq ";
                foreach (string prefix in prefixes.Take(100))
                    provider.Suggest(searcher, suggestions, null, context + prefix, [], safe: true, CancellationToken.None);
                var times = new double[prefixes.Length];
                double quality = 0;
                for (int i = 0; i < prefixes.Length; i++)
                {
                    long started = Stopwatch.GetTimestamp();
                    var found = provider.Suggest(searcher, suggestions, null, context + prefixes[i], [], safe: true, CancellationToken.None);
                    times[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    quality += score(prefixes[i], found.Select(text => text[context.Length..]).ToArray());
                }

                Array.Sort(times);
                return (quality / prefixes.Length, times[(int)(times.Length * .5)], times[(int)(times.Length * .95)]);
            }
        }
    }

    // One missing, extra, wrong or swapped letter. The first and last letters stay correct.
    private static string Misspell(string word, Random random)
    {
        while (true)
        {
            int at = random.Next(1, word.Length - 1);
            char letter = (char)('a' + random.Next(26));
            string result = random.Next(4) switch
            {
                0 => word.Remove(at, 1),
                1 => word.Insert(at, letter.ToString()),
                2 => word[..at] + letter + word[(at + 1)..],
                _ when at + 1 < word.Length - 1 => word[..at] + word[at + 1] + word[at] + word[(at + 2)..],
                _ => word,
            };
            if (result != word)
                return result;
        }
    }

    // Syllables give words shared beginnings, unlike uniformly random letters.
    private static string RandomWord(Random random)
    {
        const string consonants = "bcdfghjklmnprstvwz";
        const string vowels = "aeiou";
        return string.Concat(Enumerable.Range(0, random.Next(2, 5)).Select(_ =>
            $"{consonants[random.Next(consonants.Length)]}{vowels[random.Next(vowels.Length)]}" +
            (random.Next(3) == 0 ? consonants[random.Next(consonants.Length)].ToString() : "")));
    }
}
