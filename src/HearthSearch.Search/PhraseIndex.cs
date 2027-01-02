using System.Runtime.InteropServices;
using HearthSearch.Core.Indexing;
using Lucene.Net.Analysis;
using Lucene.Net.Analysis.TokenAttributes;
using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Util;

namespace HearthSearch.Search;

/// <summary>A word that follows a context of one or two words on a number of indexed pages.</summary>
internal readonly record struct Continuation(string[] Context, string Word, int Pages);

/// <summary>
/// An immutable table of the words that most often follow one or two other words. Entries are ordered by context and
/// then by page weight, so a lookup is a binary search.
/// </summary>
internal sealed class PhraseIndex
{
    // Two contexts and a word share one 64-bit key. Identifier zero means that there is no earlier word.
    internal const int WordBits = 21;
    internal const int MaximumWords = (1 << WordBits) - 1;
    private const int ContinuationsPerContext = 64;

    private static readonly HashSet<string> TextFields = [IndexFields.Title, IndexFields.Headings, IndexFields.Body];
    private static readonly HashSet<string> LoadedFields = [.. TextFields, IndexFields.UpdatedAt];

    private readonly long[] contexts;
    private readonly int[] following;
    private readonly int[] pages;
    private readonly string[] words;
    private readonly Dictionary<string, int> identifiers;

    private PhraseIndex(long[] contexts, int[] following, int[] pages, string[] words)
    {
        this.contexts = contexts;
        this.following = following;
        this.pages = pages;
        this.words = words;
        identifiers = new Dictionary<string, int>(words.Length, StringComparer.Ordinal);
        for (int i = 1; i < words.Length; i++)
            identifiers.Add(words[i], i);
    }

    public int Count => contexts.Length;

    /// <summary>
    /// Counts phrases on a bounded sample of live pages. Crawled pages have random identifiers, so the first pages in
    /// identifier order are an even sample of the index.
    /// </summary>
    public static (PhraseIndex Index, long Generation) Build(
        ISearcherSource source, int maximumPages, PopularityDecay decay = default)
    {
        const int batchSize = 200;
        var counter = new PhraseCounter(source.Analyzer);
        long? generation = null;
        string? last = null;
        for (int read = 0; read < maximumPages;)
        {
            // Each batch uses its own snapshot, so a long build does not delay replacing or closing the index.
            int size = Math.Min(batchSize, maximumPages - read);
            var batch = source.Search((searcher, current) =>
            {
                generation ??= current;
                return ReadPages(searcher, ref last, size);
            }, CancellationToken.None);
            foreach (var (texts, updatedAt) in batch)
                counter.AddPage(texts, decay.Weight(updatedAt));
            if (batch.Count < size)
                break;
            read += size;
        }

        return (counter.ToIndex(), generation ?? 0);
    }

    /// <summary>
    /// Returns words that follow the context and start with the given letters. Words that follow both context words
    /// come first, then words that follow only the last one. Each group is ordered by page weight.
    /// </summary>
    public IEnumerable<Continuation> Next(IReadOnlyList<string> context, string start)
    {
        if (context.Count == 0 || !identifiers.TryGetValue(context[^1], out int last))
            yield break;

        var returned = new HashSet<int>();
        if (context.Count > 1 && identifiers.TryGetValue(context[^2], out int earlier))
        {
            foreach (var (word, count) in Following((long)earlier << WordBits | (long)last))
            {
                if (words[word].StartsWith(start, StringComparison.Ordinal) && returned.Add(word))
                    yield return new Continuation([context[^2], context[^1]], words[word], count);
            }
        }

        foreach (var (word, count) in Following(last))
        {
            if (words[word].StartsWith(start, StringComparison.Ordinal) && returned.Add(word))
                yield return new Continuation([context[^1]], words[word], count);
        }
    }

    internal static PhraseIndex Create(Dictionary<long, PhraseCount> counts, List<string> vocabulary, int maximumEntries)
    {
        // A phrase on a single page is usually not a useful suggestion, and most phrases occur only once.
        var entries = counts.Where(entry => entry.Value.Pages > 1)
            .Select(entry => (Key: entry.Key, Pages: entry.Value.Pages, Weight: entry.Value.Weight)).ToList();
        if (entries.Count > maximumEntries)
        {
            entries.Sort(static (left, right) =>
                left.Weight != right.Weight ? right.Weight.CompareTo(left.Weight) : left.Key.CompareTo(right.Key));
            entries.RemoveRange(maximumEntries, entries.Count - maximumEntries);
        }

        entries.Sort((left, right) =>
        {
            int order = (left.Key >> WordBits).CompareTo(right.Key >> WordBits);
            if (order == 0)
                order = right.Weight.CompareTo(left.Weight);
            return order != 0 ? order : string.CompareOrdinal(
                vocabulary[(int)(left.Key & MaximumWords)], vocabulary[(int)(right.Key & MaximumWords)]);
        });

        // Renumber the words so that those without a retained phrase take no memory.
        var renumbered = new Dictionary<int, int>();
        var words = new List<string> { "" };
        var contexts = new List<long>(entries.Count);
        var following = new List<int>(entries.Count);
        var pages = new List<int>(entries.Count);
        long previous = -1;
        int position = 0;
        foreach (var (key, count, _) in entries)
        {
            long context = key >> WordBits;
            position = context == previous ? position + 1 : 0;
            previous = context;
            if (position >= ContinuationsPerContext)
                continue;
            contexts.Add((long)Renumber((int)(context >> WordBits)) << WordBits | (long)Renumber((int)(context & MaximumWords)));
            following.Add(Renumber((int)(key & MaximumWords)));
            pages.Add(count);
        }

        // Renumbering changes the order of contexts but must keep the order within each one.
        int[] sorted = Enumerable.Range(0, contexts.Count).OrderBy(i => contexts[i]).ToArray();
        return new PhraseIndex([.. sorted.Select(i => contexts[i])], [.. sorted.Select(i => following[i])],
            [.. sorted.Select(i => pages[i])], [.. words]);

        int Renumber(int word)
        {
            if (word == 0)
                return 0;
            ref int number = ref CollectionsMarshal.GetValueRefOrAddDefault(renumbered, word, out bool known);
            if (!known)
            {
                number = words.Count;
                words.Add(vocabulary[word]);
            }

            return number;
        }
    }

    private IEnumerable<(int Word, int Pages)> Following(long context)
    {
        int low = 0;
        int high = contexts.Length;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (contexts[middle] < context)
                low = middle + 1;
            else
                high = middle;
        }

        for (; low < contexts.Length && contexts[low] == context; low++)
            yield return (following[low], pages[low]);
    }

    private static List<(string[] Texts, long UpdatedAt)> ReadPages(IndexSearcher searcher, ref string? last, int count)
    {
        var pages = new List<(string[], long)>(count);
        if (MultiFields.GetTerms(searcher.IndexReader, IndexFields.Id)?.GetEnumerator() is not { } identifiers)
            return pages;

        bool available;
        if (last is null)
        {
            available = identifiers.MoveNext();
        }
        else
        {
            var status = identifiers.SeekCeil(new BytesRef(last));
            available = status == TermsEnum.SeekStatus.FOUND
                ? identifiers.MoveNext() : status == TermsEnum.SeekStatus.NOT_FOUND;
        }

        var live = MultiFields.GetLiveDocs(searcher.IndexReader);
        for (; available && pages.Count < count; available = identifiers.MoveNext())
        {
            last = identifiers.Term.Utf8ToString();
            int page = identifiers.Docs(live, null, DocsFlags.NONE).NextDoc();
            if (page == DocIdSetIterator.NO_MORE_DOCS)
                continue;
            var document = searcher.Doc(page, LoadedFields);
            long updatedAt = document.GetField(IndexFields.UpdatedAt)?.GetInt64Value() ?? 0;
            pages.Add(([.. TextFields.SelectMany(document.GetValues)], updatedAt));
        }

        return pages;
    }
}

/// <summary>The pages that contain a phrase, and their total weight after time decay.</summary>
internal record struct PhraseCount(int Pages, float Weight);

/// <summary>Counts the pages that contain each sequence of two or three words, within fixed memory limits.</summary>
internal sealed class PhraseCounter(Analyzer analyzer, int maximumEntries = 500_000, int maximumCounts = 2_000_000)
{
    private const int MaximumTextLength = 20_000;

    private readonly Dictionary<string, int> identifiers = new(StringComparer.Ordinal);
    private readonly List<string> vocabulary = [""];
    private readonly Dictionary<long, PhraseCount> counts = [];
    private readonly HashSet<long> page = [];
    private int discarded;

    public void AddPage(IEnumerable<string> texts, float weight = 1)
    {
        // Repetition within one page does not make a phrase more popular.
        page.Clear();
        foreach (string text in texts)
            Read(text.Length <= MaximumTextLength ? text : text[..MaximumTextLength]);
        foreach (long key in page)
        {
            ref var count = ref CollectionsMarshal.GetValueRefOrAddDefault(counts, key, out _);
            count.Pages++;
            count.Weight += weight;
        }

        // Discard the rarest phrases when the table is full. Frequent phrases lose at most the discarded count.
        while (counts.Count > maximumCounts)
        {
            discarded++;
            foreach (var (key, count) in counts)
            {
                if (count.Pages <= discarded)
                    counts.Remove(key);
            }
        }
    }

    public PhraseIndex ToIndex() => PhraseIndex.Create(counts, vocabulary, maximumEntries);

    private void Read(string text)
    {
        var known = identifiers.GetAlternateLookup<ReadOnlySpan<char>>();
        using var stream = analyzer.GetTokenStream(IndexFields.Body, text);
        var term = stream.AddAttribute<ICharTermAttribute>();
        var offset = stream.AddAttribute<IOffsetAttribute>();
        long earlier = 0;
        long previous = 0;
        int end = 0;
        stream.Reset();
        while (stream.IncrementToken())
        {
            // Words in different sentences or clauses do not form a phrase.
            if (!Joins(text.AsSpan(end, Math.Max(0, offset.StartOffset - end))))
                earlier = previous = 0;
            end = offset.EndOffset;

            var letters = term.Buffer.AsSpan(0, term.Length);
            if (!known.TryGetValue(letters, out int word))
            {
                if (vocabulary.Count > PhraseIndex.MaximumWords)
                {
                    earlier = previous = 0;
                    continue;
                }

                word = vocabulary.Count;
                vocabulary.Add(letters.ToString());
                known[letters] = word;
            }

            if (previous != 0)
            {
                page.Add(previous << PhraseIndex.WordBits | (long)word);
                if (earlier != 0)
                    page.Add(earlier << (2 * PhraseIndex.WordBits) | previous << PhraseIndex.WordBits | (long)word);
            }

            earlier = previous;
            previous = word;
        }

        stream.End();
    }

    private static bool Joins(ReadOnlySpan<char> gap)
    {
        foreach (char c in gap)
        {
            if (!char.IsWhiteSpace(c) && c != '-')
                return false;
        }

        return true;
    }
}
