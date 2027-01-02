using HearthSearch.Core.Configuration;
using HearthSearch.Core.Indexing;
using Lucene.Net.Search;
using Lucene.Net.Index;
using Lucene.Net.Util;

namespace HearthSearch.Search;

internal readonly record struct RankedCandidate(int DocId, string Id, double Score, string Host, string? ContentHash, ulong? SimHash);

/// <summary>
/// Reranks a bounded BM25 candidate set using normalized text relevance, authority and freshness.
/// </summary>
internal sealed class CandidateReranker(SearchOptions options, TimeProvider timeProvider)
{
    private const double MillisecondsPerDay = 86_400_000.0;
    private sealed record Columns(NumericDocValues Authority, NumericDocValues? UpdatedAt,
        SortedDocValues? Host, SortedDocValues? ContentHash, NumericDocValues? SimHash, IBits? SimHashPresent);
    private static readonly HashSet<string> LegacyHostField = [IndexFields.Host];

    public IReadOnlyList<RankedCandidate> Rerank(
        IndexSearcher searcher,
        ScoreDoc[] candidates,
        ParsedQuery query,
        CancellationToken cancellationToken)
    {
        if (candidates.Length == 0)
            return [];

        double maxBm25 = 0.0;
        for (int i = 0; i < candidates.Length; i++)
        {
            if (candidates[i].Score > maxBm25)
                maxBm25 = candidates[i].Score;
        }

        long nowMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var (authorityWeight, freshnessWeight) = Weights(query);
        double totalWeight = options.TextWeight + options.AuthorityWeight + options.FreshnessWeight;
        double decayRate = Math.Log(2.0) / options.FreshnessHalfLifeDays;

        // Doc values belong to a single segment and must not be shared by concurrent queries.
        var leaves = searcher.IndexReader.Leaves;
        var columns = new Columns?[leaves.Count];
        var ranked = new RankedCandidate[candidates.Length];
        for (int i = 0; i < candidates.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hit = candidates[i];
            int segment = leaves.Count == 1 ? 0 : ReaderUtil.SubIndex(hit.Doc, leaves);
            var leaf = leaves[segment];
            var values = columns[segment] ??= new Columns(
                leaf.AtomicReader.GetNumericDocValues(IndexFields.Authority),
                leaf.AtomicReader.GetNumericDocValues(IndexFields.UpdatedAt),
                leaf.AtomicReader.GetSortedDocValues(IndexFields.Host),
                leaf.AtomicReader.GetSortedDocValues(IndexFields.ContentHash),
                leaf.AtomicReader.GetNumericDocValues(IndexFields.SimHash),
                leaf.AtomicReader.GetDocsWithField(IndexFields.SimHash));
            int row = hit.Doc - leaf.DocBase;

            // StableOrder already returned the identifier as the second sort key.
            string id = ((BytesRef)((FieldDoc)hit).Fields[1]).Utf8ToString();
            double normText = maxBm25 > 0.0 ? Math.Clamp(hit.Score / maxBm25, 0.0, 1.0) : 0.0;
            double authority = Math.Clamp(BitConverter.Int64BitsToDouble(values.Authority.Get(row)), 0.0, 1.0);
            long updatedAt = values.UpdatedAt?.Get(row) ?? 0;
            double freshness = ComputeFreshness(updatedAt, nowMs, decayRate);

            double combined = (options.TextWeight * normText +
                authorityWeight * authority +
                freshnessWeight * freshness) / totalWeight;

            string host = ReadString(values.Host, row) ?? searcher.Doc(hit.Doc, LegacyHostField).Get(IndexFields.Host);
            string? hash = ReadString(values.ContentHash, row);
            ulong? fingerprint = values.SimHashPresent?.Get(row) == true && values.SimHash is not null
                ? unchecked((ulong)values.SimHash.Get(row)) : null;
            ranked[i] = new RankedCandidate(hit.Doc, id, combined, host, hash, fingerprint);
        }

        Array.Sort(ranked, static (left, right) =>
        {
            int scoreOrder = right.Score.CompareTo(left.Score);
            return scoreOrder != 0 ? scoreOrder : string.CompareOrdinal(left.Id, right.Id);
        });

        return ranked;
    }

    private (double Authority, double Freshness) Weights(ParsedQuery query)
    {
        double authority = options.AuthorityWeight;
        double freshness = options.FreshnessWeight;
        if (!options.IntentRankingEnabled || authority == 0 || freshness == 0)
            return (authority, freshness);

        bool timely = false, navigation = false, evergreen = false;
        foreach (var clause in query.Clauses)
        {
            if (clause.Excluded || clause.Kind != QueryClauseKind.Word)
                continue;

            switch (clause.Value)
            {
                case "latest" or "today" or "breaking" or "recent" or "news":
                    timely = true;
                    break;
                case "login" or "homepage" or "official" or "portal":
                    navigation = true;
                    break;
                case "definition" or "history" or "tutorial" or "guide" or "reference":
                    evergreen = true;
                    break;
            }
        }

        // Transfer only between the secondary signals, keeping text relevance fixed.
        double transfer = (timely, navigation, evergreen) switch
        {
            (true, false, false) => authority / 2,
            (false, true, false) => -freshness * 0.75,
            (false, false, true) => -freshness / 2,
            _ => 0
        };
        return (authority - transfer, freshness + transfer);
    }

    private static string? ReadString(SortedDocValues? column, int row)
    {
        int ordinal = column?.GetOrd(row) ?? -1;
        if (ordinal < 0) return null;
        var value = new BytesRef();
        column!.LookupOrd(ordinal, value);
        return value.Utf8ToString();
    }

    internal static double ComputeFreshness(long updatedAtMs, long nowMs, double decayRate)
    {
        if (updatedAtMs <= 0)
            return 0.0;

        double ageDays = Math.Max(0.0, (nowMs - updatedAtMs) / MillisecondsPerDay);
        return Math.Exp(-decayRate * ageDays);
    }
}
