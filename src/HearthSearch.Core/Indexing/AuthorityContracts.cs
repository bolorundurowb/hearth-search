namespace HearthSearch.Core.Indexing;

public readonly record struct LinkEdge(int SourceIndex, int DestinationIndex);

public sealed record LinkGraphSnapshot(
    IReadOnlyList<string> DocumentIds,
    IReadOnlyList<LinkEdge> Edges, IReadOnlyList<string>? Hosts = null);

public sealed record AuthorityScore(string DocumentId, double Score);

public sealed record AuthorityPublication(long Generation, int PublishedCount, int ReindexedCount);

public interface IAuthorityStorage
{
    Task<LinkGraphSnapshot> ReadLinkGraphAsync(CancellationToken cancellationToken);

    Task<AuthorityPublication> PublishGenerationAsync(
        IReadOnlyList<AuthorityScore> scores,
        double minimumScoreDelta,
        CancellationToken cancellationToken);
}
