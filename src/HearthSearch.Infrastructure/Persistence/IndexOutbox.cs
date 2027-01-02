using System.Data.Common;
using System.Text.Json;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Indexing;

namespace HearthSearch.Infrastructure.Persistence;

public sealed record IndexChange(long Sequence, string Id, bool Stale, IndexedDocument? Document);
/// <param name="Pending">All unacknowledged changes. Counted only when reading from the start.</param>
/// <param name="More">Whether the batch ended at a size limit, so further changes may be waiting.</param>
public sealed record IndexBatch(long Pending, long Checkpoint, IReadOnlyList<IndexChange> Changes, bool More);

public sealed class IndexOutbox(DatabaseOptions options) : IAsyncDisposable
{
    private const int AcknowledgementChunk = 1000;

    private readonly DatabaseWorkerQueue queue = new(1, options.QueueCapacity);

    public Task<IndexBatch> ReadAsync(CancellationToken token, long after = 0, long through = long.MaxValue) =>
        queue.ExecuteAsync(() => DatabaseTransaction.Read(options.Path, connection =>
        {
            long pending = after > 0 ? 0 : Scalar(connection, "SELECT COUNT(*) FROM index_changes WHERE processed_at IS NULL");
            long checkpoint = after > 0 ? 0 : Scalar(connection,
                "SELECT COALESCE((SELECT id FROM index_changes WHERE processed_at IS NOT NULL ORDER BY id DESC LIMIT 1), 0)");
            var changes = new List<IndexChange>();
            if (after == 0 && pending == 0)
                return new IndexBatch(pending, checkpoint, changes, false);

            long authorityGeneration = Scalar(connection, "SELECT COALESCE(MAX(generation),0) FROM search_authority");
            using var command = DatabaseConnection.Command(connection, """
                SELECT c.id, c.document_id, c.document_version, c.operation,
                    (SELECT MAX(document_version) FROM index_changes WHERE document_id = c.document_id),
                    d.version, d.canonical_url, d.title, d.body, d.metadata, d.updated_at,
                    COALESCE(a.score, 0.0), d.content_hash
                FROM index_changes c
                LEFT JOIN documents d ON d.id = c.document_id
                LEFT JOIN search_authority a ON a.document_id = c.document_id AND a.generation = $authorityGeneration
                WHERE c.processed_at IS NULL AND c.id > $after AND c.id <= $through ORDER BY c.id LIMIT $limit
                """, ("$limit", options.BatchSize), ("$after", after), ("$through", through), ("$authorityGeneration", authorityGeneration));
            using var row = command.ExecuteReader();
            long bytes = 0;
            bool full = false;
            while (row.Read())
            {
                token.ThrowIfCancellationRequested();
                string id = row.GetString(1);
                long version = row.GetInt64(2);
                bool delete = row.GetString(3) == "delete";
                bool stale = version < row.GetInt64(4) ||
                    (!row.IsDBNull(5) && row.GetInt64(5) > version);
                IndexedDocument? document = null;
                if (!delete && !stale)
                {
                    if (row.IsDBNull(5) || row.GetInt64(5) != version)
                        throw new InvalidDataException("Outbox version has no matching document.");
                    document = ReadDocument(row, id, version, 6);
                    bytes += 2L * (document.Body.Length + document.Title.Length);
                    if (bytes > options.MaximumBatchBytes && changes.Count > 0)
                    {
                        full = true;
                        break;
                    }
                }
                changes.Add(new(row.GetInt64(0), id, stale, document));
            }
            row.Close();
            for (int i = 0; i < changes.Count; i++)
            {
                if (changes[i].Document is { } document)
                    changes[i] = changes[i] with { Document = document with { Media = Media(connection, document.Id, token), IncomingAnchors = Anchors(connection, document.CanonicalUrl, token) } };
            }
            return new IndexBatch(pending, checkpoint, changes, full || changes.Count == options.BatchSize);
        }, token), token);

    public Task<long> WatermarkAsync(CancellationToken token) =>
        queue.ExecuteAsync(() => DatabaseTransaction.Read(options.Path, connection =>
            Scalar(connection, "SELECT COALESCE(MAX(id),0) FROM index_changes"), token), token);

    public Task<List<IndexedDocument>> ScanAsync(string after, string through, CancellationToken token) =>
        queue.ExecuteAsync(() => DatabaseTransaction.Read(options.Path, connection =>
        {
            long authorityGeneration = Scalar(connection, "SELECT COALESCE(MAX(generation),0) FROM search_authority");
            using var command = DatabaseConnection.Command(connection, """
                SELECT d.id, d.version, d.canonical_url, d.title, d.body, d.metadata, d.updated_at,
                    COALESCE(a.score, 0.0), d.content_hash
                FROM documents d
                LEFT JOIN search_authority a ON a.document_id = d.id AND a.generation = $authorityGeneration
                WHERE d.id > $after AND d.id <= $through AND NOT EXISTS (
                    SELECT 1 FROM index_changes c WHERE c.document_id = d.id
                    AND c.operation = 'delete' AND c.document_version >= d.version)
                ORDER BY d.id LIMIT $limit
                """, ("$after", after), ("$through", through), ("$limit", options.BatchSize), ("$authorityGeneration", authorityGeneration));
            using var row = command.ExecuteReader();
            var documents = new List<IndexedDocument>();
            long bytes = 0;
            while (row.Read())
            {
                token.ThrowIfCancellationRequested();
                var document = ReadDocument(row, row.GetString(0), row.GetInt64(1), 2);
                bytes += 2L * (document.Body.Length + document.Title.Length);
                if (bytes > options.MaximumBatchBytes && documents.Count > 0)
                    break;
                documents.Add(document);
            }
            row.Close();
            for (int i = 0; i < documents.Count; i++)
                documents[i] = documents[i] with { Media = Media(connection, documents[i].Id, token), IncomingAnchors = Anchors(connection, documents[i].CanonicalUrl, token) };
            return documents;
        }, token), token);

    public Task<string> LastIdAsync(CancellationToken token) =>
        queue.ExecuteAsync(() => DatabaseTransaction.Read(options.Path, connection =>
        {
            using var command = DatabaseConnection.Command(connection, "SELECT COALESCE(MAX(id),'') FROM documents");
            return (string)command.ExecuteScalar()!;
        }, token), token);

    private static IndexedDocument ReadDocument(DbDataReader row, string id, long version, int offset)
    {
        var metadata = row.IsDBNull(offset + 3) ? null : JsonSerializer.Deserialize<PageMetadata>(row.GetString(offset + 3));
        return new(id, version, row.GetString(offset), row.GetString(offset + 1), row.GetString(offset + 2),
            metadata?.Headings ?? [], metadata?.Language ?? "", row.GetInt64(offset + 4), row.GetDouble(offset + 5), [], metadata?.Favicon?.AbsoluteUri, row.GetString(offset + 6), metadata?.SimHash);
    }

    private static long Scalar(DbConnection connection, string sql)
    {
        using var command = DatabaseConnection.Command(connection, sql);
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private static List<string> Anchors(DbConnection connection, string url, CancellationToken token)
    {
        using var command = DatabaseConnection.Command(connection, """
            SELECT d.host, MIN(l.anchor_text) FROM links l JOIN documents d ON d.id = l.source_document_id
            WHERE l.destination_url = $url AND d.canonical_url <> $url AND l.anchor_text IS NOT NULL AND l.anchor_text <> ''
            GROUP BY d.host ORDER BY d.host LIMIT 32
            """, ("$url", url));
        using var row = command.ExecuteReader();
        var anchors = new List<string>();
        while (row.Read())
        {
            token.ThrowIfCancellationRequested();
            string label = row.GetString(1);
            anchors.Add(label[..Math.Min(label.Length, 200)]);
        }
        return anchors.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<IndexedMedia> Media(DbConnection connection, string id, CancellationToken token)
    {
        using var command = DatabaseConnection.Command(connection,
            "SELECT kind, url, title, alt_text, width, height FROM media WHERE document_id = $id", ("$id", id));
        using var row = command.ExecuteReader();
        var media = new List<IndexedMedia>();
        while (row.Read())
        {
            token.ThrowIfCancellationRequested();
            media.Add(new(row.GetString(0), row.GetString(1), row.IsDBNull(2) ? null : row.GetString(2),
                row.IsDBNull(3) ? null : row.GetString(3), row.IsDBNull(4) ? null : row.GetInt32(4),
                row.IsDBNull(5) ? null : row.GetInt32(5)));
        }
        return media;
    }

    public Task AcknowledgeAsync(IReadOnlyCollection<long> sequences, CancellationToken token) =>
        queue.ExecuteAsync(() => DatabaseTransaction.Write(options.Path, connection =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (long[] chunk in sequences.Chunk(AcknowledgementChunk))
            {
                token.ThrowIfCancellationRequested();
                // Filtering on processed_at as well makes Turso scan the pending index for every row.
                DatabaseConnection.Execute(connection, """
                    UPDATE index_changes SET processed_at = $now WHERE id IN (SELECT value FROM json_each($ids))
                    """, ("$now", now), ("$ids", JsonSerializer.Serialize(chunk)));
            }
            return true;
        }, token), token);

    public ValueTask DisposeAsync() => queue.DisposeAsync();
}
