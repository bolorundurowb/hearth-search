namespace HearthSearch.Infrastructure.Persistence;

internal static class InitialSchema
{
    internal static readonly string[] Statements =
    [
        """
        CREATE TABLE documents (
            id TEXT PRIMARY KEY NOT NULL,
            canonical_url TEXT NOT NULL UNIQUE,
            host TEXT NOT NULL,
            title TEXT NOT NULL,
            body TEXT NOT NULL,
            content_hash TEXT NOT NULL,
            version INTEGER NOT NULL CHECK (version > 0),
            fetched_at INTEGER NOT NULL,
            updated_at INTEGER NOT NULL,
            metadata TEXT,
            policy_state TEXT NOT NULL DEFAULT 'allowed'
        )
        """,
        "CREATE INDEX documents_version ON documents(version)",
        """
        CREATE TABLE crawl_jobs (
            id TEXT PRIMARY KEY NOT NULL,
            seed_configuration TEXT NOT NULL,
            scope TEXT NOT NULL,
            limits TEXT NOT NULL,
            status TEXT NOT NULL,
            statistics TEXT NOT NULL DEFAULT '{}'
        )
        """,
        """
        CREATE TABLE crawl_frontier (
            url TEXT PRIMARY KEY NOT NULL,
            job_id TEXT NOT NULL REFERENCES crawl_jobs(id),
            host TEXT NOT NULL,
            priority INTEGER NOT NULL,
            due_at INTEGER NOT NULL,
            status TEXT NOT NULL,
            lease_token TEXT,
            lease_expires_at INTEGER,
            attempt_count INTEGER NOT NULL DEFAULT 0 CHECK (attempt_count >= 0),
            depth INTEGER NOT NULL DEFAULT 0 CHECK (depth >= 0)
        )
        """,
        "CREATE INDEX frontier_due ON crawl_frontier(status, due_at, priority, host)",
        "CREATE INDEX frontier_lease ON crawl_frontier(status, lease_expires_at)",
        "CREATE INDEX frontier_job ON crawl_frontier(job_id, status)",
        """
        CREATE TABLE links (
            source_document_id TEXT NOT NULL REFERENCES documents(id),
            destination_url TEXT NOT NULL,
            destination_document_id TEXT REFERENCES documents(id),
            PRIMARY KEY (source_document_id, destination_url)
        )
        """,
        "CREATE INDEX links_destination ON links(destination_url, source_document_id)",
        "CREATE INDEX links_destination_document ON links(destination_document_id)",
        """
        CREATE TABLE media (
            document_id TEXT NOT NULL REFERENCES documents(id),
            kind TEXT NOT NULL,
            url TEXT NOT NULL,
            alt_text TEXT,
            title TEXT,
            width INTEGER,
            height INTEGER,
            metadata TEXT,
            PRIMARY KEY (document_id, kind, url)
        )
        """,
        """
        CREATE TABLE index_changes (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            document_id TEXT NOT NULL,
            document_version INTEGER NOT NULL CHECK (document_version > 0),
            operation TEXT NOT NULL CHECK (operation IN ('upsert', 'delete')),
            processed_at INTEGER,
            UNIQUE (document_id, document_version)
        )
        """,
        "CREATE INDEX index_changes_pending ON index_changes(processed_at, id)",
        """
        CREATE TABLE search_authority (
            document_id TEXT NOT NULL REFERENCES documents(id),
            generation INTEGER NOT NULL,
            score REAL NOT NULL,
            computed_at INTEGER NOT NULL,
            PRIMARY KEY (generation, document_id)
        )
        """,
        """
        CREATE TABLE query_events (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            query TEXT NOT NULL,
            result_count INTEGER NOT NULL,
            elapsed_ms INTEGER NOT NULL,
            occurred_at INTEGER NOT NULL,
            clicked_document_id TEXT
        )
        """,
        "CREATE INDEX query_events_retention ON query_events(occurred_at)"
    ];
}
