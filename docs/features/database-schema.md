# Database schema and migrations

Hearth Search stores crawl jobs, documents and pending index changes in Turso. The schema for [issue 5](https://github.com/bolorundurowb/hearth-search/issues/5) uses version 0.8.3 of the embedded provider.

## Initialisation and storage

Create the parent directory for the database file, then call `SchemaMigrator.Migrate(path, cancellationToken)` before accepting work. The migrator enables MVCC and records the initial schema and its migration history in one transaction.

Turso 0.8.3 requires an exclusive transaction (`BEGIN`) for schema changes. Document writes use `BEGIN CONCURRENT`. If a migration fails or you cancel it, Turso rolls it back. On subsequent runs, the migrator checks the SHA-256 checksum of each recorded migration and rejects altered statements or unsupported history.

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

Migration 2 adds [frontier scheduling](crawling-frontier-fetching-extraction.md). Migration 3 rebuilds `index_changes` without `AUTOINCREMENT` and keeps its rows. `AUTOINCREMENT` only prevents the reuse of IDs after the newest rows are deleted. Hearth Search never deletes these rows, so new IDs still increase without it. Any future pruning must keep the newest row.

Migration 4 creates `result_reports` with a random identifier, page address, category, optional comment, UTC creation time in Unix milliseconds and resolution flag. It is independent of the document outbox and does not require an index rebuild. Back up the database before upgrading. Older builds reject newer migration histories. See [retention and access](search-api.md#result-reports).

Migration 5 creates `crawl_activity` with the site, start time, number of successful visits, last visit and first saved document of each job. It also creates `crawl_failures` with the host, reason and time of recent failures. Jobs created before this migration have no activity row, so the interface shows their visits as unknown. No index rebuild is needed. See [crawl administration](crawl-administration.md#stored-data).

Migration 7 adds `crawl_defaults` for [new crawl limits](crawl-administration.md#instance-settings). An empty table selects deployment defaults.

Migration 8 adds `provider_settings` for [external provider controls](search-api.md#manage-external-providers). Each changed engine name stores an enabled flag and a consent revision. Back up the stopped instance before upgrading. Restore the prior backup before reverting to an older build. No index rebuild is required.

Migration 9 adds `search_analytics` with a day number (days since 1 January 0001), a measure name and a total. It holds no queries or addresses. No index rebuild is needed. See [search analytics](search-analytics.md#storage-and-overhead).

Migration 10 creates `operator_audit` and `operator_alerts` with indexes for retention and active incidents. It adds `failures_time` on `crawl_failures(occurred)` for the rolling failure count. See [operator alerts and audit retention](operator-alerts.md#configuration-and-retention).

Indexes support document version, canonical URL, due frontier work, expired leases, job status, incoming and outgoing links, pending index changes and query retention. Index changes deliberately retain document IDs independently of the current document row so deletion events can survive removal of the document. All timestamps in the document contract and migration history are Unix milliseconds.

The Core document storage contract exposes URL lookup and version-aware upsert. Infrastructure binds every data value as a parameter and opens a fresh non-pooled connection for each operation. A newer document version and its outbox event commit atomically. An equal or older version returns false without an event. Unique canonical URLs prevent competing IDs for the same canonical URL.

## Operations and verification

The migration and document operations are synchronous worker-level primitives. API startup migration, bounded workers, conflict retries and batch imports are described in [transactional persistence and fixture import](transactional-persistence.md). Call synchronous operations only on dedicated database workers.

Integration tests use temporary real Turso databases to verify schema creation, repeated migration, checksum mismatch rejection, parameter binding and version-aware document/outbox writes. The complete Release test suite passed on Windows x64. Linux deployment validation and native dependency redistribution review remain release requirements. See the [Turso feasibility study](../phase-0/turso-feasibility.md) for the verified package versions, licences and native dependency review status.
