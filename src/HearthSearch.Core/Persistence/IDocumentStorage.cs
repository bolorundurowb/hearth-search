namespace HearthSearch.Core.Persistence;

public sealed record StoredDocument(
    string Id, string CanonicalUrl, string Host, string Title, string Body,
    string ContentHash, long Version, long FetchedAt, long UpdatedAt);

public sealed record DocumentSummary(string Id, string Title, long Version, long FetchedAt, long UpdatedAt);

public interface IDocumentStorage
{
    StoredDocument? FindByUrl(string canonicalUrl, CancellationToken cancellationToken);
    bool Upsert(StoredDocument document, CancellationToken cancellationToken);
}

public interface IAsyncDocumentStorage
{
    Task<DocumentSummary?> InspectAsync(string url, CancellationToken token);
    Task<bool> RemoveAsync(string url, string id, long version, CancellationToken token);
    Task<StoredDocument?> FindByUrlAsync(string canonicalUrl, CancellationToken cancellationToken);
    Task<int> UpsertBatchAsync(IReadOnlyList<StoredDocument> documents, CancellationToken cancellationToken);
}
