using HearthSearch.Core.Indexing;
using HearthSearch.Indexing;
using Xunit;
using OmniAssert;

namespace HearthSearch.IntegrationTests;

public sealed class PageRankCalculatorTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void EmptyAndSingleNodeGraphsProduceExpectedScores()
    {
        Ensure.Must(PageRankCalculator.Compute(new LinkGraphSnapshot([], []), cancellationToken: Token)).BeEmpty();

        var single = (PageRankCalculator.Compute(new LinkGraphSnapshot(["a"], []), cancellationToken: Token)).RequireSingle();
        Ensure.Must(single.DocumentId).Be("a");
        Ensure.Must(Math.Round(single.Score, 6)).Be(Math.Round(1.0, 6));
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

        Ensure.Must(Math.Round(scores["hub"], 6)).Be(Math.Round(1.0, 6));
        Ensure.Must(scores["hub"] > scores["a"]).BeTrue();
        Ensure.Must(Math.Round(scores["b"], 6)).Be(Math.Round(scores["a"], 6));
        Ensure.Must(Math.Round(scores["c"], 6)).Be(Math.Round(scores["b"], 6));
    }

    [Fact]
    public void IgnoresSelfLinksAndOutOfRangeEdgesDeterministically()
    {
        var graph = new LinkGraphSnapshot(
            ["a", "b"],
            [new LinkEdge(0, 0), new LinkEdge(0, 1), new LinkEdge(1, 99), new LinkEdge(-1, 0)]);

        var first = PageRankCalculator.Compute(graph, cancellationToken: Token);
        var second = PageRankCalculator.Compute(graph, cancellationToken: Token);

        Ensure.Must(second).BeSequenceEqual(first);
        Ensure.Must(first[1].Score > first[0].Score).BeTrue();
    }

    [Fact]
    public void HostWeightingFavoursIndependentReferences()
    {
        var graph = new LinkGraphSnapshot(["a", "b", "menu", "resource", "external"],
            [new(0, 2), new(0, 3), new(1, 2), new(1, 3), new(4, 3)],
            ["site", "site", "site", "resource", "external"]);
        var baseline = PageRankCalculator.Compute(graph, cancellationToken: Token);
        var weighted = PageRankCalculator.Compute(graph, cancellationToken: Token, internalLinkWeight: 0.25, distinctReferringHosts: true);
        Ensure.Must(weighted[2].Score < baseline[2].Score).BeTrue();
        Ensure.Must(Math.Round(weighted[3].Score, 6)).Be(Math.Round(1.0, 6));
    }

    [Fact]
    public void RejectsInvalidParameters()
    {
        var graph = new LinkGraphSnapshot(["a"], []);

        Ensure.Throws<ArgumentOutOfRangeException>(() => PageRankCalculator.Compute(graph, dampingFactor: 0, cancellationToken: Token));
        Ensure.Throws<ArgumentOutOfRangeException>(() => PageRankCalculator.Compute(graph, dampingFactor: 1, cancellationToken: Token));
        Ensure.Throws<ArgumentOutOfRangeException>(() => PageRankCalculator.Compute(graph, maxIterations: 0, cancellationToken: Token));
        Ensure.Throws<ArgumentOutOfRangeException>(() => PageRankCalculator.Compute(graph, convergenceTolerance: 0, cancellationToken: Token));
    }
}
