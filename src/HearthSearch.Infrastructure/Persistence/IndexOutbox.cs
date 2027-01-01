using System.Data.Common;
using System.Text.Json;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Indexing;

namespace HearthSearch.Infrastructure.Persistence;

public sealed record IndexChange(long Sequence, string Id, bool Stale, IndexedDocument? Document);
public sealed record IndexBatch(long Pending, long Checkpoint, IReadOnlyList<IndexChange> Changes);

public sealed class IndexOutbox(DatabaseOptions options) : IAsyncDisposable
{
    private readonly DatabaseWorkerQueue queue = new(1, options.QueueCapacity);

    public Task<IndexBatch> ReadAsync(CancellationToken token) =>
        queue.ExecuteAsync(() => DatabaseTransaction.Write(options.Path, connection =>
        {
            long pending = Scalar(connection, "SELECT COUNT(*) FROM index_changes WHERE processed_at IS NULL");
            long checkpoint = Scalar(connection, "SELECT COALESCE(MAX(id),0) FROM index_changes WHERE processed_at IS NOT NULL");
            var changes = new List<IndexChange>();
            if (pending == 0)
                return new IndexBatch(pending, checkpoint, changes);

            long authorityGeneration = Scalar(connection, "SELECT COALESCE(MAX(generation),0) FROM search_authority");
            using var command = DatabaseConnection.Command(connection, """
                SELECT c.id, c.document_id, c.document_version, c.operation,
                    (SELECT MAX(document_version) FROM index_changes WHERE document_id = c.document_id),
                    d.version, d.canonical_url, d.title, d.body, d.metadata, d.updated_at,
                    COALESCE(a.score, 0.0)
                FROM index_changes c
                LEFT JOIN documents d ON d.id = c.document_id
                LEFT JOIN search_authority a ON a.document_id = c.document_id AND a.generation = $authorityGeneration
                WHERE c.processed_at IS NULL ORDER BY c.id LIMIT $limit
                """, ("$limit", options.BatchSize), ("$authorityGeneration", authorityGeneration));
            using var row = command.ExecuteReader();
            long bytes = 0;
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
                    var metadata = row.IsDBNull(9) ? null : JsonSerializer.Deserialize<PageMetadata>(row.GetString(9));
                    document = new(id, version, row.GetString(6), row.GetString(7), row.GetString(8),
                        metadata?.Headings ?? [], metadata?.Language ?? "", row.GetInt64(10), row.GetDouble(11), []);
                    bytes += 2L * (document.Body.Length + document.Title.Length);
                    if (bytes > options.MaximumBatchBytes && changes.Count > 0)
                        break;
                }
                changes.Add(new(row.GetInt64(0), id, stale, document));
            }
            row.Close();
            for (int i = 0; i < changes.Count; i++)
            {
                if (changes[i].Document is { } document)
                    changes[i] = changes[i] with { Document = document with { Media = Media(connection, document.Id, token) } };
            }
            return new IndexBatch(pending, checkpoint, changes);
        }, token), token);

    private static long Scalar(DbConnection connection, string sql)
    {
        using var command = DatabaseConnection.Command(connection, sql);
        return Convert.ToInt64(command.ExecuteScalar());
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

    public Task AcknowledgeAsync(IndexBatch batch, CancellationToken token) =>
        queue.ExecuteAsync(() => DatabaseTransaction.Write(options.Path, connection =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var change in batch.Changes)
            {
                token.ThrowIfCancellationRequested();
                DatabaseConnection.Execute(connection, """
                    UPDATE index_changes SET processed_at = $now WHERE id = $id AND processed_at IS NULL
                    """, ("$now", now), ("$id", change.Sequence));
            }
            return true;
        }, token), token);

    public ValueTask DisposeAsync() => queue.DisposeAsync();
}
