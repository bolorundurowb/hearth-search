# Architecture

Hearth Search is a self-hosted web search and discovery engine. An operator starts from seed URLs, and a public-web crawl follows eligible links onto other hosts to build a private local index. A single instance cannot copy the entire internet; it gathers as much as its crawl budget, politeness rules, storage and hardware allow. The [technical implementation plan](technical-plan.md) defines the complete target design and delivery phases. This document describes the module boundaries and enduring architectural decisions, and records implementation status.

## Search preferences and reports

The API enforces [search and operator permissions](features/access-control.md) on separate endpoint groups. Accounts are deployment-managed. Expiring sessions are process-local and revocable. The deployment token remains available for recovery and existing clients.

The [browser](features/web-frontend.md#search-preferences-and-privacy) stores preferences, saved items and optional history on the device. Forwarding consent lives only in the current search component. The [reports API](features/search-api.md#result-reports) uses a dedicated bounded Turso worker and the operator access filter for moderation. Reports have no effect on ranking or indexing.

The [operator journal](features/operator-alerts.md) serialises alert transitions and audit writes on a dedicated bounded Turso worker. An operator filter records intent before dispatch and outcome afterwards. A background service samples the indexed failure history and outbox. The index worker reports rebuild results separately so a short failure between samples is visible.

[Search analytics](features/search-analytics.md) counts searches in memory and saves daily totals through its own bounded Turso worker, so a search never waits for the database. Its recording interface accepts only durations and flags, which keeps queries and addresses out of storage.

[Crawl administration](features/crawl-administration.md) stores each schedule in the scope of its crawl job. The same worker reads the optional `crawl_defaults` row for new jobs and replaces or removes it transactionally. The frontier worker makes schedule edits and records visits and failures, so these writes share a transaction with the queue changes they describe.

## Current implementation

ASP.NET Core hosts the six .NET 10 modules in one process. At start-up, the API applies the Turso migrations and starts the [crawler](features/crawling-frontier-fetching-extraction.md) and [index worker](features/lucene-index-schema.md). It exposes health, readiness and index status endpoints.

The [local search service](features/local-search.md) queries Lucene directly for web, image and video results. It also provides snippets, spelling suggestions, autocomplete, SafeSearch and caching. The [HTTP API](features/search-api.md) serves the Angular client. SearchRouter calls the local service directly for local requests. For explicit live or blended queries it uses the Core ILiveSearchProvider contract and an independently bounded SearXNG adapter in Infrastructure. A dedicated bounded worker loads [provider overrides](features/search-api.md#manage-external-providers) after migration and publishes a new in-memory snapshot after each committed change. Search admission checks the deployment allow-list, enabled state and consent revision without querying Turso.

## Module boundaries

| Project under src/ | Responsibility |
| --- | --- |
| HearthSearch.Core | Domain models and contracts, shared configuration |
| HearthSearch.Infrastructure | Turso access, migrations and external search providers |
| HearthSearch.Crawling | Frontier scheduling, fetching, extraction and deduplication |
| HearthSearch.Indexing | Lucene index maintenance, change replay and authority computation |
| HearthSearch.Search | Query parsing, retrieval, ranking, snippets and autocomplete |
| HearthSearch.Api | HTTP endpoints, web assets, dependency injection and background worker hosting |

Core has no infrastructure dependencies. Infrastructure, Crawling, Indexing and Search depend on Core contracts. API assembles all five modules. Search reads Lucene through `ISearcherSource`. The API supplies `LuceneSearcherSource`, which manages the active index and keeps existing readers alive during a switch. Core holds the shared field names. Maintain these project-reference boundaries as capabilities are implemented.

## Target data flow

```mermaid
flowchart LR
    UI[Angular browser client] --> API[API]
    API --> Crawler[Crawl scheduler and workers]
    Crawler --> DB[(Embedded Turso)]
    DB --> Changes[Durable index changes]
    Changes --> Indexer[Index worker]
    Indexer --> Index[(Lucene.NET)]
    API --> Search[Query and ranking pipeline]
    Search --> Index
    Search --> Live[Optional live provider]
```

### Persistence and concurrency

Embedded Turso 0.8.3 is the authoritative store for crawl jobs, documents, links, media and index changes. Its synchronous operations run on dedicated, bounded database workers. Callers await queue admission and completion. Write operations use explicit concurrent transactions, with fresh connections and bounded retries for conflicts. Read-only work uses an ordinary snapshot transaction, because a concurrent transaction writes to disk even when it changes nothing.

Persist document updates and corresponding index changes atomically. Cancel queued work and check cancellation between bounded native operations. The [feasibility study](phase-0/turso-feasibility.md) records the evidence and remaining deployment-platform validation.

### Crawling and recovery

Use a durable, domain-aware frontier with recoverable leases. Bound fetch, parsing and persistence independently and propagate backpressure. Apply destination and redirect validation, robots policies, timeouts, response-size limits and per-host controls. Persist accepted work so jobs can recover across restarts. Jobs with `AllowExternal` enqueue eligible public links on other hosts until the page budget is reached, the job is paused or cancelled, or no eligible URLs remain. The budget counts accepted URLs, which also bounds the queue, and public-web jobs have no depth limit by default. Administration starts new jobs with that setting. `POST /api/crawl` accepts `allowExternal` and keeps site-scoped jobs as the API default. Existing jobs keep the scope stored when they were created.

### Indexing and search

Lucene.NET is a rebuildable derived index. The [index schema and lifecycle](features/lucene-index-schema.md) define persistent fields, analyser and schema metadata, stable identity, explicit BM25 and independent refresh and commit primitives. Process durable index changes using stable document identifiers and versions. Commit the index before acknowledging changes in Turso and replay safely after a crash. The index worker scans versioned documents in bounded transactions, replays pending changes through a sampled watermark and publishes the committed directory by replacing CURRENT. Existing readers finish on the retired generation. A persistent REBUILD file requests the same process after index loss.

Use bounded BM25 retrieval and top-K reranking with authority and freshness. Keep local queries independent of external provider calls, and make live search optional. Sanitise extracted content and generated snippets.

### Web frontend

The browser frontend is a standalone Angular application with TypeScript, Angular Router, Signals, RxJS and typed HttpClient services. Angular provides consistent component, routing and form conventions for search and administrative workflows. Keep API contracts at the service boundary, use shared brand tokens and lazy-load administration routes to limit the initial search bundle. ASP.NET Core serves the compiled browser assets and same-origin REST endpoints. Node.js is a development and build dependency. See the [frontend feature plan](features/web-frontend.md).

### Hosting and operations

Host modules in one ASP.NET Core application with independently bounded workloads, typed options, cancellation, structured logs and telemetry. Preserve the database and index in persistent storage. The initial deployment model uses one application instance per local index. The [operations guide](operations.md) covers configuration, backup, recovery and upgrades. Container distribution is planned for Linux amd64 and arm64.

## Maintaining this document

Update this architecture when module responsibilities, data ownership, interfaces, dependencies or core invariants change. Record the rationale and trade-offs in the relevant feature document and align the technical plan when its decisions change. See the [documentation guide](README.md) for feature-level records.
