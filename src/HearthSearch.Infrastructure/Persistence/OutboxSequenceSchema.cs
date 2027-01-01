namespace HearthSearch.Infrastructure.Persistence;

internal static class OutboxSequenceSchema
{
    // AUTOINCREMENT made every insert update one shared sequence row, which cost about 1 ms per row
    // and made concurrent writers conflict. It only prevents reuse of deleted identifiers, and
    // index changes are never deleted.
    internal static readonly string[] Statements =
    [
        """
        CREATE TABLE index_changes_rebuilt (
            id INTEGER PRIMARY KEY,
            document_id TEXT NOT NULL,
            document_version INTEGER NOT NULL CHECK (document_version > 0),
            operation TEXT NOT NULL CHECK (operation IN ('upsert', 'delete')),
            processed_at INTEGER,
            UNIQUE (document_id, document_version)
        )
        """,
        """
        INSERT INTO index_changes_rebuilt (id, document_id, document_version, operation, processed_at)
        SELECT id, document_id, document_version, operation, processed_at FROM index_changes ORDER BY id
        """,
        "DROP TABLE index_changes",
        "ALTER TABLE index_changes_rebuilt RENAME TO index_changes",
        "CREATE INDEX index_changes_pending ON index_changes(processed_at, id)"
    ];
}
