# Database schema and migrations

Implements [issue 5](https://github.com/bolorundurowb/hearth-search/issues/5) using the embedded Turso provider pinned to 0.8.3.

## Initialization and storage

Run SchemaMigrator.Migrate(path, cancellationToken) once during initialization before admitting database work. The caller supplies the database file path and creates its parent directory if needed. The migrator enables MVCC and runs the initial DDL and migration history insert in one transaction. Turso 0.8.3 requires an exclusive transaction for DDL (BEGIN); regular document writes use BEGIN CONCURRENT. A failed or cancelled migration rolls back. A subsequent invocation verifies the recorded SHA-256 checksum of the immutable migration statements and rejects changed or unsupported history.

The initial migration defines these tables.

| Table | Identity and purpose |
| --- | --- |
| documents | Stable ID, unique canonical URL, host, title, body, metadata, content hash, policy state, version and timestamps |
| crawl_jobs | Job ID, seed configuration, scope, limits, status and statistics |
| crawl_frontier | Unique URL, job, host, priority, due time, lease token and expiry, status, attempts and depth |
| links | Source document and destination URL, with optional resolved document ID |
| media | Document, kind and URL, with alt text, title, dimensions and metadata |
| index_changes | Monotonic event ID, unique document/version, upsert or delete operation and processing timestamp |
| search_authority | Generation and document, score and computation timestamp |
| query_events | Event ID, query, result count, latency, timestamp and optional click |
| schema_migrations | Migration ID, checksum and application timestamp |

Indexes support document version, canonical URL, due frontier work, expired leases, job status, incoming and outgoing links, pending index changes and query retention. Index changes deliberately retain document IDs independently of the current document row so deletion events can survive removal of the document. All timestamps in the document contract and migration history are Unix milliseconds.

The Core document storage contract exposes URL lookup and version-aware upsert. Infrastructure binds every data value as a parameter and opens a fresh non-pooled connection for each operation. A newer document version and its outbox event commit atomically. An equal or older version returns false without an event. Unique canonical URLs prevent competing IDs for the same canonical URL.

## Operations and verification

The migration and document operations are synchronous worker-level primitives. API startup integration, bounded worker queues, conflict retries and other repository operations are subsequent persistence work. Call the migration before workers begin and invoke document operations on dedicated database workers once those are available. No database access is added to request handlers by this change.

Integration tests use temporary real Turso databases to verify schema creation, repeated migration, checksum mismatch rejection, parameter binding and version-aware document/outbox writes. The complete Release test suite passed on Windows x64. Linux deployment validation and native dependency redistribution review remain release requirements. See the [Turso feasibility study](../phase-0/turso-feasibility.md) for the verified package versions, licenses and native dependency review status.
