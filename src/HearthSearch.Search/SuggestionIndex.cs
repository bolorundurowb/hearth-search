using Lucene.Net.Index;
using Lucene.Net.Util;
using Lucene.Net.Util.Fst;
using Int64 = J2N.Numerics.Int64;

namespace HearthSearch.Search;

internal readonly record struct WeightedTerm(string Term, int Weight);

/// <summary>
/// An immutable weighted finite-state transducer over indexed words. It finds the most frequent completions of a
/// prefix without visiting every match, and tolerates one edit in the prefix.
/// </summary>
internal sealed class SuggestionIndex
{
    private const int MinimumFuzzyLength = 4;
    private const int MaximumFuzzyLength = 32;
    private const int MaximumVisitedArcs = 20_000;

    private static readonly Outputs<Int64> Costs = PositiveInt32Outputs.Singleton;
    private static readonly Comparer<Int64> CheapestFirst =
        Comparer<Int64>.Create(static (left, right) => ((long)left).CompareTo((long)right));

    // Null when the vocabulary is empty.
    private readonly FST<Int64>? transducer;

    private SuggestionIndex(FST<Int64>? transducer, int count)
    {
        this.transducer = transducer;
        Count = count;
    }

    public int Count { get; }

    public long SizeInBytes => transducer?.GetSizeInBytes() ?? 0;

    /// <summary>Indexes the most frequent words of the given fields. The weight sums document frequencies over fields.</summary>
    public static SuggestionIndex Build(
        IndexReader reader, IReadOnlyList<string> fields, int maximumTerms, CancellationToken cancellationToken)
    {
        // The least frequent word is evicted first, so memory stays bounded however large the vocabulary is.
        var retained = new PriorityQueue<WeightedTerm, int>();
        int examined = 0;
        foreach (var term in MergedTerms(reader, fields))
        {
            if (++examined % 1024 == 0)
                cancellationToken.ThrowIfCancellationRequested();
            if (retained.Count < maximumTerms)
                retained.Enqueue(term, term.Weight);
            else
                retained.EnqueueDequeue(term, term.Weight);
        }

        return Build(retained.UnorderedItems.Select(item => item.Element), cancellationToken);
    }

    internal static SuggestionIndex Build(IEnumerable<WeightedTerm> terms, CancellationToken cancellationToken)
    {
        // The transducer needs its input in label order, and labels are UTF-16 code units.
        var ordered = terms.ToArray();
        Array.Sort(ordered, static (left, right) => string.CompareOrdinal(left.Term, right.Term));
        var builder = new Builder<Int64>(FST.INPUT_TYPE.BYTE2, Costs);
        for (int i = 0; i < ordered.Length; i++)
        {
            if (i % 1024 == 0)
                cancellationToken.ThrowIfCancellationRequested();
            // Shortest-path search finds the lowest cost, so frequent words must be cheap.
            builder.Add(Labels(ordered[i].Term), (Int64)((long)int.MaxValue - ordered[i].Weight));
        }

        return new SuggestionIndex(ordered.Length == 0 ? null : builder.Finish(), ordered.Length);
    }

    /// <summary>Returns the most frequent words that start with the prefix. Equal weights are in ordinal order.</summary>
    public IReadOnlyList<WeightedTerm> Complete(string prefix, int count)
    {
        if (transducer is null)
            return [];
        var reader = transducer.GetBytesReader();
        var node = transducer.GetFirstArc(new FST.Arc<Int64>());
        var cost = Costs.NoOutput;
        foreach (char label in prefix)
        {
            if (transducer.FindTargetArc(label, node, node, reader) is null)
                return [];
            cost = Costs.Add(cost, node.Output);
        }

        return Cheapest([new Start(node, cost, prefix)], count);
    }

    /// <summary>
    /// Returns the most frequent words whose start is one insertion, deletion, substitution or transposition away from
    /// the prefix. The first letter must be correct. Words that start with the prefix itself may be included.
    /// </summary>
    public IReadOnlyList<WeightedTerm> CompleteFuzzy(string prefix, int count)
    {
        if (transducer is null || prefix.Length is < MinimumFuzzyLength or > MaximumFuzzyLength)
            return [];
        var reader = transducer.GetBytesReader();
        var node = transducer.GetFirstArc(new FST.Arc<Int64>());
        if (transducer.FindTargetArc(prefix[0], node, node, reader) is null)
            return [];

        var starts = new List<Start>();
        int visited = 0;
        int[] first = Enumerable.Range(0, prefix.Length + 1).ToArray();
        int[] second = new int[prefix.Length + 1];
        second[0] = 1;
        for (int i = 1; i < second.Length; i++)
            second[i] = i - 1;
        Visit(node, Costs.Add(Costs.NoOutput, node.Output), prefix[..1], first, second);
        return Cheapest(starts, count);

        // Each row holds the distances between the path so far and every start of the typed prefix.
        void Visit(FST.Arc<Int64> parent, Int64 cost, string path, int[] beforePrevious, int[] previous)
        {
            if (!FST<Int64>.TargetHasArcs(parent))
                return;
            var arc = transducer.ReadFirstTargetArc(parent, new FST.Arc<Int64>(), reader);
            while (visited++ < MaximumVisitedArcs)
            {
                if (arc.Label != FST.END_LABEL)
                {
                    char label = (char)arc.Label;
                    int[] row = new int[previous.Length];
                    row[0] = previous[0] + 1;
                    int closest = row[0];
                    for (int i = 1; i < row.Length; i++)
                    {
                        row[i] = Math.Min(Math.Min(row[i - 1], previous[i]) + 1,
                            previous[i - 1] + (prefix[i - 1] == label ? 0 : 1));
                        if (i > 1 && prefix[i - 2] == label && prefix[i - 1] == path[^1])
                            row[i] = Math.Min(row[i], beforePrevious[i - 2] + 1);
                        closest = Math.Min(closest, row[i]);
                    }

                    // The last typed letter must be used. Otherwise "chim" would match everything starting with "chi".
                    bool usesLastLetter = label == prefix[^1] || label == prefix[^2] && path[^1] == prefix[^1];
                    if (row[^1] <= 1 && usesLastLetter)
                    {
                        starts.Add(new Start(new FST.Arc<Int64>().CopyFrom(arc), Costs.Add(cost, arc.Output), path + label));
                    }
                    else if (closest <= 1)
                    {
                        Visit(new FST.Arc<Int64>().CopyFrom(arc), Costs.Add(cost, arc.Output), path + label, previous, row);
                    }
                }

                if (arc.IsLast)
                    return;
                transducer.ReadNextArc(arc, reader);
            }
        }
    }

    private readonly record struct Start(FST.Arc<Int64> Node, Int64 Cost, string Path);

    private WeightedTerm[] Cheapest(IReadOnlyList<Start> starts, int count)
    {
        if (starts.Count == 0)
            return [];
        var searcher = new Lucene.Net.Util.Fst.Util.TopNSearcher<Int64>(transducer, count, count, CheapestFirst);
        foreach (var start in starts)
            searcher.AddStartPaths(start.Node, start.Cost, allowEmptyString: true, Labels(start.Path));
        return searcher.Search()
            .Select(path => new WeightedTerm(Text(path.Input), (int)(int.MaxValue - (long)path.Output)))
            .ToArray();
    }

    private static Int32sRef Labels(string text)
    {
        var labels = new Int32sRef(text.Length);
        for (int i = 0; i < text.Length; i++)
            labels.Int32s[i] = text[i];
        labels.Length = text.Length;
        return labels;
    }

    private static string Text(Int32sRef labels) => string.Create(labels.Length, labels, static (span, source) =>
    {
        for (int i = 0; i < span.Length; i++)
            span[i] = (char)source.Int32s[source.Offset + i];
    });

    private static IEnumerable<WeightedTerm> MergedTerms(IndexReader reader, IReadOnlyList<string> fields)
    {
        var active = new List<TermsEnum>();
        foreach (string field in fields)
        {
            if (MultiFields.GetTerms(reader, field)?.GetEnumerator() is { } terms && terms.MoveNext())
                active.Add(terms);
        }

        while (active.Count > 0)
        {
            var smallest = active[0].Term;
            foreach (var terms in active)
            {
                if (terms.Term.CompareTo(smallest) < 0)
                    smallest = terms.Term;
            }

            // Advancing an enumerator can overwrite its current term.
            smallest = BytesRef.DeepCopyOf(smallest);
            long documents = 0;
            for (int i = active.Count - 1; i >= 0; i--)
            {
                if (!active[i].Term.BytesEquals(smallest))
                    continue;
                documents += active[i].DocFreq;
                if (!active[i].MoveNext())
                    active.RemoveAt(i);
            }

            if (smallest.Length > 0)
                yield return new WeightedTerm(smallest.Utf8ToString(), (int)Math.Min(documents, int.MaxValue));
        }
    }
}
