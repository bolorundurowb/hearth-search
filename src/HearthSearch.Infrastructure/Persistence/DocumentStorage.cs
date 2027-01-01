using System.Data.Common;
using HearthSearch.Core.Persistence;

namespace HearthSearch.Infrastructure.Persistence;

// Invoke on dedicated database workers. Each attempt owns a fresh connection.
public sealed class DocumentStorage(string path) : IDocumentStorage
{
    public StoredDocument? FindByUrl(string canonicalUrl, CancellationToken cancellationToken)
    {
        return DatabaseTransaction.Retry(() =>
        {
            using var connection = DatabaseConnection.Open(path);
            using var command = DatabaseConnection.Command(connection, """
                SELECT id, canonical_url, host, title, body, content_hash, version, fetched_at, updated_at
                FROM documents WHERE canonical_url = $url
                """, ("$url", canonicalUrl));
            using var reader = command.ExecuteReader();
            cancellationToken.ThrowIfCancellationRequested();
            return reader.Read()
                ? new StoredDocument(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetInt64(6),
                    reader.GetInt64(7), reader.GetInt64(8))
                : null;
        }, cancellationToken);
    }

    public bool Upsert(StoredDocument document, CancellationToken cancellationToken) =>
        UpsertBatch([document], cancellationToken) == 1;

    public int UpsertBatch(IReadOnlyList<StoredDocument> documents, CancellationToken cancellationToken) =>
        DatabaseTransaction.Write(path,
            connection => WriteBatch(connection, documents, cancellationToken), cancellationToken);

    private static int WriteBatch(
        DbConnection connection, IReadOnlyList<StoredDocument> documents, CancellationToken cancellationToken)
    {
        int changed = 0;
        foreach (var document in documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (WriteDocument(connection, document, cancellationToken))
                changed++;
        }

        return changed;
    }

    internal static bool WriteDocument(DbConnection connection, StoredDocument document, CancellationToken cancellationToken)
    {
        using var command = DatabaseConnection.Command(connection, """
            INSERT INTO documents (id, canonical_url, host, title, body, content_hash, version, fetched_at, updated_at)
            VALUES ($id, $url, $host, $title, $body, $hash, $version, $fetched, $updated)
            ON CONFLICT(id) DO UPDATE SET
                canonical_url = excluded.canonical_url, host = excluded.host, title = excluded.title,
                body = excluded.body, content_hash = excluded.content_hash, version = excluded.version,
                fetched_at = excluded.fetched_at, updated_at = excluded.updated_at
            WHERE excluded.version > documents.version
            """, ("$id", document.Id), ("$url", document.CanonicalUrl), ("$host", document.Host),
            ("$title", document.Title), ("$body", document.Body), ("$hash", document.ContentHash),
            ("$version", document.Version), ("$fetched", document.FetchedAt), ("$updated", document.UpdatedAt));
        bool changed = command.ExecuteNonQuery() > 0;
        cancellationToken.ThrowIfCancellationRequested();
        if (changed)
            DatabaseConnection.Execute(connection, """
                INSERT INTO index_changes (document_id, document_version, operation)
                VALUES ($id, $version, 'upsert')
                """, ("$id", document.Id), ("$version", document.Version));
        return changed;
    }
}
