using System.Data.Common;
using HearthSearch.Core.Persistence;

namespace HearthSearch.Infrastructure.Persistence;

// Invoke on dedicated database workers. Each attempt owns a fresh connection.
public sealed class DocumentStorage(string path) : IDocumentStorage
{
    public DocumentSummary? Inspect(string url, CancellationToken token) =>
        DatabaseTransaction.Read(path, connection =>
        {
            using var command = DatabaseConnection.Command(connection, """
                SELECT id, substr(title, 1, 300), version, fetched_at, updated_at
                FROM documents WHERE canonical_url = $url
                """, ("$url", url));
            using var row = command.ExecuteReader();
            token.ThrowIfCancellationRequested();
            return row.Read() ? new DocumentSummary(row.GetString(0), row.GetString(1), row.GetInt64(2),
                row.GetInt64(3), row.GetInt64(4)) : null;
        }, token);

    public bool Remove(string url, string id, long version, CancellationToken token) =>
        DatabaseTransaction.Write(path, connection =>
        {
            using var match = DatabaseConnection.Command(connection,
                "SELECT 1 FROM documents WHERE canonical_url = $url AND id = $id AND version = $version",
                ("$url", url), ("$id", id), ("$version", version));
            if (match.ExecuteScalar() == null) return false;

            // Removing outgoing anchor text also changes the search fields of its targets.
            var targets = new List<string>();
            using (var links = DatabaseConnection.Command(connection, """
                SELECT destination_url FROM links WHERE source_document_id = $id AND anchor_text <> ''
                """, ("$id", id)))
            using (var rows = links.ExecuteReader())
                while (rows.Read())
                {
                    token.ThrowIfCancellationRequested();
                    targets.Add(rows.GetString(0));
                }
            foreach (var target in targets)
                RefreshAnchorTarget(connection, id, target, token);

            void Execute(string sql)
            {
                token.ThrowIfCancellationRequested();
                DatabaseConnection.Execute(connection, sql, ("$id", id));
            }
            Execute("DELETE FROM links WHERE source_document_id = $id");
            Execute("UPDATE links SET destination_document_id = NULL WHERE destination_document_id = $id");
            Execute("DELETE FROM media WHERE document_id = $id");
            Execute("DELETE FROM search_authority WHERE document_id = $id");
            Execute("UPDATE crawl_activity SET first_document = NULL WHERE first_document = $id");
            Execute("DELETE FROM documents WHERE id = $id");
            token.ThrowIfCancellationRequested();
            DatabaseConnection.Execute(connection, """
                INSERT INTO index_changes(document_id, document_version, operation) VALUES ($id, $version, 'delete')
                """, ("$id", id), ("$version", checked(version + 1)));
            return true;
        }, token);

    internal static void RefreshAnchorTarget(DbConnection connection, string id, string destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        DatabaseConnection.Execute(connection, "UPDATE documents SET version = version + 1 WHERE canonical_url = $url AND id <> $id",
            ("$url", destination), ("$id", id));
        token.ThrowIfCancellationRequested();
        DatabaseConnection.Execute(connection, """
            INSERT INTO index_changes(document_id, document_version, operation)
            SELECT id, version, 'upsert' FROM documents WHERE canonical_url = $url AND id <> $id
            """, ("$url", destination), ("$id", id));
    }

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
