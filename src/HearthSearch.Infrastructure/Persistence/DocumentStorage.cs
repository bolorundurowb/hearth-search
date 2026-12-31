using System.Data.Common;
using HearthSearch.Core.Persistence;
using Turso.Data.Sqlite;

namespace HearthSearch.Infrastructure.Persistence;

// Invoke on dedicated database workers. Each attempt owns a fresh connection.
public sealed class DocumentStorage(string path) : IDocumentStorage
{
    public StoredDocument? FindByUrl(string canonicalUrl, CancellationToken cancellationToken)
    {
        return Retry(() =>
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
        Retry(() => WriteBatch(documents, cancellationToken), cancellationToken);

    private int WriteBatch(IReadOnlyList<StoredDocument> documents, CancellationToken cancellationToken)
    {
        using var connection = DatabaseConnection.Open(path);
        DatabaseConnection.Execute(connection, "BEGIN CONCURRENT");
        try
        {
            int changed = 0;
            foreach (var document in documents)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (WriteDocument(connection, document, cancellationToken))
                    changed++;
            }

            cancellationToken.ThrowIfCancellationRequested();
            DatabaseConnection.Execute(connection, "COMMIT");
            return changed;
        }
        catch
        {
            // A conflict can have already aborted the transaction. Closing the
            // connection also discards an unfinished transaction.
            try { DatabaseConnection.Execute(connection, "ROLLBACK"); }
            catch (DbException) { }
            throw;
        }
    }

    private static bool WriteDocument(DbConnection connection, StoredDocument document, CancellationToken cancellationToken)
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

    private static T Retry<T>(Func<T> operation, CancellationToken cancellationToken)
    {
        const int maximumRetries = 16;
        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return operation(); }
            catch (SqliteException exception) when (attempt < maximumRetries && IsConflict(exception))
            {
                int backoff = Math.Min(1000, 10 * (1 << Math.Min(attempt, 7)));
                int delay = Random.Shared.Next(backoff / 2, backoff + 1);
                if (cancellationToken.WaitHandle.WaitOne(delay))
                    cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    private static bool IsConflict(SqliteException exception) =>
        exception.Message.Contains("busy", StringComparison.OrdinalIgnoreCase) ||
        exception.Message.Contains("locked", StringComparison.OrdinalIgnoreCase) ||
        exception.Message.Contains("conflict", StringComparison.OrdinalIgnoreCase);
}
