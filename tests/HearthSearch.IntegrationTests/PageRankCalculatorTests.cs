using HearthSearch.Core.Indexing;
using HearthSearch.Indexing;
using Xunit;

namespace HearthSearch.IntegrationTests;

public sealed class PageRankCalculatorTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void EmptyAndSingleNodeGraphsProduceExpectedScores()
    {
        Assert.Empty(PageRankCalculator.Compute(new LinkGraphSnapshot([], []), cancellationToken: Token));

        var single = Assert.Single(PageRankCalculator.Compute(new LinkGraphSnapshot(["a"], []), cancellationToken: Token));
        Assert.Equal("a", single.DocumentId);
        Assert.Equal(1.0, single.Score, 6);
    }

    [Fact]
    public void HubReceivingLinksOutranksLinkingSpokes()
    {
        // a, b, c all link to hub (index 3); hub is a dangling node.
        var graph = new LinkGraphSnapshot(
            ["a", "b", "c", "hub"],
            [new LinkEdge(0, 3), new LinkEdge(1, 3), new LinkEdge(2, 3)]);

        var scores = PageRankCalculator.Compute(graph, cancellationToken: Token)
            .ToDictionary(s => s.DocumentId, s => s.Score);

        Assert.Equal(1.0, scores["hub"], 6);
        Assert.True(scores["hub"] > scores["a"]);
        Assert.Equal(scores["a"], scores["b"], 6);
        Assert.Equal(scores["b"], scores["c"], 6);
    }

    [Fact]
    public void IgnoresSelfLinksAndOutOfRangeEdgesDeterministically()
    {
        var graph = new LinkGraphSnapshot(
            ["a", "b"],
            [new LinkEdge(0, 0), new LinkEdge(0, 1), new LinkEdge(1, 99), new LinkEdge(-1, 0)]);

        var first = PageRankCalculator.Compute(graph, cancellationToken: Token);
        var second = PageRankCalculator.Compute(graph, cancellationToken: Token);

        Assert.Equal(first, second);
        Assert.True(first[1].Score > first[0].Score);
    }

    [Fact]
    public void HostWeightingFavoursIndependentReferences()
    {
        var graph = new LinkGraphSnapshot(["a", "b", "menu", "resource", "external"],
            [new(0, 2), new(0, 3), new(1, 2), new(1, 3), new(4, 3)],
            ["site", "site", "site", "resource", "external"]);
        var baseline = PageRankCalculator.Compute(graph, cancellationToken: Token);
        var weighted = PageRankCalculator.Compute(graph, cancellationToken: Token, internalLinkWeight: 0.25, distinctReferringHosts: true);
        Assert.True(weighted[2].Score < baseline[2].Score);
        Assert.Equal(1.0, weighted[3].Score, 6);
    }

    [Fact]
    public void RejectsInvalidParameters()
    {
        var graph = new LinkGraphSnapshot(["a"], []);

        Assert.Throws<ArgumentOutOfRangeException>(() => PageRankCalculator.Compute(graph, dampingFactor: 0, cancellationToken: Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => PageRankCalculator.Compute(graph, dampingFactor: 1, cancellationToken: Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => PageRankCalculator.Compute(graph, maxIterations: 0, cancellationToken: Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => PageRankCalculator.Compute(graph, convergenceTolerance: 0, cancellationToken: Token));
    }
}
