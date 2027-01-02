using HearthSearch.Core.Indexing;

namespace HearthSearch.Indexing;

/// <summary>
/// Computes normalized PageRank authority scores over a sparse link graph snapshot.
/// </summary>
public static class PageRankCalculator
{
    public static IReadOnlyList<AuthorityScore> Compute(
        LinkGraphSnapshot graph,
        double dampingFactor = 0.85,
        int maxIterations = 50,
        double convergenceTolerance = 1e-6,
        CancellationToken cancellationToken = default, double internalLinkWeight = 1, bool distinctReferringHosts = false)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (!double.IsFinite(dampingFactor) || dampingFactor is <= 0 or >= 1)
            throw new ArgumentOutOfRangeException(nameof(dampingFactor), "Damping factor must be between 0 and 1.");
        if (maxIterations < 1)
            throw new ArgumentOutOfRangeException(nameof(maxIterations), "Maximum iterations must be at least 1.");
        if (!double.IsFinite(convergenceTolerance) || convergenceTolerance <= 0)
            throw new ArgumentOutOfRangeException(nameof(convergenceTolerance), "Convergence tolerance must be positive.");

        if (!double.IsFinite(internalLinkWeight) || internalLinkWeight is <= 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(internalLinkWeight));
        int nodeCount = graph.DocumentIds.Count;
        if (graph.Hosts is not null && graph.Hosts.Count != nodeCount)
            throw new ArgumentException("Graph hosts must match document IDs.", nameof(graph));
        if (nodeCount == 0)
            return [];

        if (nodeCount == 1)
            return [new AuthorityScore(graph.DocumentIds[0], 1.0)];

        // Build compressed sparse row (CSR) outgoing adjacency structure for cache-friendly iteration.
        var outDegree = new int[nodeCount];
        foreach (var edge in graph.Edges)
        {
            if (edge.SourceIndex == edge.DestinationIndex ||
                (uint)edge.SourceIndex >= (uint)nodeCount ||
                (uint)edge.DestinationIndex >= (uint)nodeCount)
                continue;
            outDegree[edge.SourceIndex]++;
        }

        var offsets = new int[nodeCount + 1];
        for (int i = 0; i < nodeCount; i++)
            offsets[i + 1] = offsets[i] + outDegree[i];

        var targets = new int[offsets[nodeCount]];
        var cursor = new int[nodeCount];
        Array.Copy(offsets, cursor, nodeCount);

        foreach (var edge in graph.Edges)
        {
            if (edge.SourceIndex == edge.DestinationIndex ||
                (uint)edge.SourceIndex >= (uint)nodeCount ||
                (uint)edge.DestinationIndex >= (uint)nodeCount)
                continue;
            targets[cursor[edge.SourceIndex]++] = edge.DestinationIndex;
        }

        var weights = new double[targets.Length];
        var totals = new double[nodeCount];
        var referringCounts = new Dictionary<(string, int), int>();
        if (graph.Hosts is { } hosts && distinctReferringHosts)
            for (int source = 0; source < nodeCount; source++)
                for (int e = offsets[source]; e < offsets[source + 1]; e++)
                {
                    var key = (hosts[source], targets[e]);
                    referringCounts[key] = referringCounts.GetValueOrDefault(key) + 1;
                }
        for (int source = 0; source < nodeCount; source++)
            for (int e = offsets[source]; e < offsets[source + 1]; e++)
            {
                double weight = 1;
                if (graph.Hosts is { } hostNames)
                {
                    if (hostNames[source] == hostNames[targets[e]]) weight *= internalLinkWeight;
                    if (distinctReferringHosts) weight /= referringCounts[(hostNames[source], targets[e])];
                }
                weights[e] = weight;
                totals[source] += weight;
            }

        var rank = new double[nodeCount];
        var next = new double[nodeCount];
        double initial = 1.0 / nodeCount;
        Array.Fill(rank, initial);

        double baseRank = (1.0 - dampingFactor) / nodeCount;

        for (int iteration = 0; iteration < maxIterations; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            double danglingSum = 0.0;
            for (int i = 0; i < nodeCount; i++)
            {
                if (outDegree[i] == 0)
                    danglingSum += rank[i];
            }

            double sharedContribution = baseRank + dampingFactor * danglingSum / nodeCount;
            Array.Fill(next, sharedContribution);

            for (int source = 0; source < nodeCount; source++)
            {
                int degree = outDegree[source];
                if (degree == 0)
                    continue;

                double contribution = dampingFactor * rank[source] / totals[source];
                int start = offsets[source];
                int end = offsets[source + 1];
                for (int e = start; e < end; e++)
                    next[targets[e]] += contribution * weights[e];
            }

            double delta = 0.0;
            for (int i = 0; i < nodeCount; i++)
                delta += Math.Abs(next[i] - rank[i]);

            (rank, next) = (next, rank);
            if (delta < convergenceTolerance)
                break;
        }

        // Normalize scores to [0, 1] relative to the highest-authority node so the scale is stable across corpus sizes.
        double maxRank = 0.0;
        for (int i = 0; i < nodeCount; i++)
        {
            if (rank[i] > maxRank)
                maxRank = rank[i];
        }

        var results = new AuthorityScore[nodeCount];
        for (int i = 0; i < nodeCount; i++)
        {
            double normalized = maxRank > 0.0 ? Math.Clamp(rank[i] / maxRank, 0.0, 1.0) : 0.0;
            results[i] = new AuthorityScore(graph.DocumentIds[i], normalized);
        }

        return results;
    }
}
