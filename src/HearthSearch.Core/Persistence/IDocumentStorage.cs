namespace HearthSearch.Core.Persistence;

public sealed record StoredDocument(
    string Id, string CanonicalUrl, string Host, string Title, string Body,
    string ContentHash, long Version, long FetchedAt, long UpdatedAt);

public interface IDocumentStorage
{
    StoredDocument? FindByUrl(string canonicalUrl, CancellationToken cancellationToken);
    bool Upsert(StoredDocument document, CancellationToken cancellationToken);
}
