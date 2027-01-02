using HearthSearch.Core.Configuration;
using HearthSearch.Core.Indexing;

namespace HearthSearch.Infrastructure.Persistence;

public sealed class AuthorityStorage(DatabaseOptions options, TimeProvider? clock = null)
    : IAuthorityStorage, IAsyncDisposable
{
    private readonly DatabaseWorkerQueue queue = new(1, options.QueueCapacity);
    private readonly TimeProvider timeProvider = clock ?? TimeProvider.System;

    public Task<LinkGraphSnapshot> ReadLinkGraphAsync(CancellationToken cancellationToken) =>
        queue.ExecuteAsync(() => DatabaseTransaction.Retry(() =>
        {
            using var connection = DatabaseConnection.Open(options.Path);
            var ids = new List<string>();
            var hosts = new List<string>();
            var indexById = new Dictionary<string, int>(StringComparer.Ordinal);

            using (var docCommand = DatabaseConnection.Command(connection, "SELECT id, host FROM documents ORDER BY id"))
            using (var reader = docCommand.ExecuteReader())
            {
                while (reader.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string id = reader.GetString(0);
                    indexById[id] = ids.Count;
                    ids.Add(id);
                    hosts.Add(reader.GetString(1));
                }
            }

            if (ids.Count == 0)
                return new LinkGraphSnapshot([], []);

            var edges = new List<LinkEdge>();
            var seen = new HashSet<(int Source, int Destination)>();
            using (var linkCommand = DatabaseConnection.Command(connection, """
                SELECT l.source_document_id, COALESCE(l.destination_document_id, d.id)
                FROM links l
                LEFT JOIN documents d ON l.destination_document_id IS NULL AND d.canonical_url = l.destination_url
                WHERE COALESCE(l.destination_document_id, d.id) IS NOT NULL
                """))
            using (var reader = linkCommand.ExecuteReader())
            {
                while (reader.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string sourceId = reader.GetString(0);
                    string destinationId = reader.GetString(1);
                    if (!indexById.TryGetValue(sourceId, out int sourceIndex) ||
                        !indexById.TryGetValue(destinationId, out int destinationIndex) ||
                        sourceIndex == destinationIndex)
                        continue;

                    if (seen.Add((sourceIndex, destinationIndex)))
                        edges.Add(new LinkEdge(sourceIndex, destinationIndex));
                }
            }

            return new LinkGraphSnapshot(ids, edges, hosts);
        }, cancellationToken), cancellationToken);

    public Task<AuthorityPublication> PublishGenerationAsync(
        IReadOnlyList<AuthorityScore> scores,
        double minimumScoreDelta,
        CancellationToken cancellationToken) =>
        queue.ExecuteAsync(() => DatabaseTransaction.Write(options.Path, connection =>
        {
            long currentGeneration;
            using (var genCommand = DatabaseConnection.Command(
                connection, "SELECT COALESCE(MAX(generation), 0) FROM search_authority"))
            {
                currentGeneration = Convert.ToInt64(genCommand.ExecuteScalar());
            }

            var previousScores = new Dictionary<string, double>(StringComparer.Ordinal);
            if (currentGeneration > 0)
            {
                using var prevCommand = DatabaseConnection.Command(
                    connection,
                    "SELECT document_id, score FROM search_authority WHERE generation = $generation",
                    ("$generation", currentGeneration));
                using var reader = prevCommand.ExecuteReader();
                while (reader.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    previousScores[reader.GetString(0)] = reader.GetDouble(1);
                }
            }

            long nextGeneration = currentGeneration + 1;
            long computedAt = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
            int reindexed = 0;

            foreach (var entry in scores)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DatabaseConnection.Execute(connection, """
                    INSERT INTO search_authority (document_id, generation, score, computed_at)
                    VALUES ($id, $generation, $score, $computedAt)
                    """,
                    ("$id", entry.DocumentId),
                    ("$generation", nextGeneration),
                    ("$score", entry.Score),
                    ("$computedAt", computedAt));

                double previous = previousScores.GetValueOrDefault(entry.DocumentId, 0.0);
                if (Math.Abs(entry.Score - previous) >= minimumScoreDelta)
                {
                    long? newVersion = null;
                    using (var bumpCommand = DatabaseConnection.Command(connection, """
                        UPDATE documents SET version = version + 1 WHERE id = $id RETURNING version
                        """, ("$id", entry.DocumentId)))
                    {
                        var result = bumpCommand.ExecuteScalar();
                        if (result is not null and not DBNull)
                            newVersion = Convert.ToInt64(result);
                    }

                    if (newVersion is { } version)
                    {
                        DatabaseConnection.Execute(connection, """
                            INSERT INTO index_changes (document_id, document_version, operation)
                            VALUES ($id, $version, 'upsert')
                            """, ("$id", entry.DocumentId), ("$version", version));
                        reindexed++;
                    }
                }
            }

            // Only the newest generation is read. Older ones would grow by one row per document each run.
            DatabaseConnection.Execute(connection,
                "DELETE FROM search_authority WHERE generation < $generation", ("$generation", nextGeneration));
            return new AuthorityPublication(nextGeneration, scores.Count, reindexed);
        }, cancellationToken), cancellationToken);

    public ValueTask DisposeAsync() => queue.DisposeAsync();
}
