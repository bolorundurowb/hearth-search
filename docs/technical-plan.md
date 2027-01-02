# Hearth Search technical implementation plan

This plan sets out the design and delivery phases for Hearth Search, a self-hosted web search engine. An operator starts from seed URLs, and the crawler follows eligible public links so the instance builds a private local index of the web. A single instance cannot copy the entire internet. It covers work in progress and proposed features. See the [architecture](architecture.md) for the current implementation and the [feature guides](README.md) for operational details.

## Visual identity and theme

Use the following design tokens for light and dark modes. The main interface should have warm neutral surfaces, ember primary actions, blue links and restrained gold accents.

### Light theme

| Role | Name | Hex | Use |
|---|---|---|---|
| Primary | Hearth Ember | #C4452D | Logo, primary buttons, active states |
| Accent | Kindling Gold | #E9A23B | Badges, highlights and hover accents |
| Text | Soot | #1F1D1A | Text and headers |
| Background | Parchment | #FBF6EE | Page background |
| Surface | Warm White | #FFFDF9 | Cards, panels, search box |
| Muted | Ash | #6B625A | Secondary text and metadata |
| Border | Hearthstone | #D8CEC2 | Dividers and inputs |
| Success | Moss | #4F7A5A | Indexed and successful states |
| Warning | Amber | #B7791F | Warnings and crawl limits |
| Error | Brick | #B23A3A | Failed crawls and errors |
| Link/info | Search Blue | #2F6F8F | Links, information and focus rings |

### Dark theme

| Role | Hex |
|---|---|
| Background | #171512 |
| Surface | #211E1A |
| Text | #F4EDE3 |
| Muted text | #B8AEA3 |
| Border | #3A342E |
| Primary | #E06A4A |
| Accent | #F2B45C |
| Link/info | #7FB6D4 |

Use the supplied stylesheet as the starting point for theme implementation. Apply the theme to the existing UI, including tabs, search box, result cards, controls, empty and loading states, errors, and crawl/index status. Respect system preferences with a persistent manual theme override. Use Soot text on gold badges and dark-mode primary fills where necessary for contrast. Verify normal-size text against WCAG AA contrast and keyboard focus visibility. Keep large surfaces flat and warm. Use ember-to-gold gradients sparingly in brand accents.

**Assets:** [Primary logo](../assets/branding/hearth-search-logo.png), [standalone icon](../assets/branding/hearth-search-icon.png), [theme tokens](../assets/branding/hearth-search-theme.css).

## 1. Objective and scope

Build Hearth Search in C# on .NET 10. One application should serve queries while it crawls the public web from seed URLs and updates its private index. Preserve the search capabilities and browser experience documented in the GhostSearch audit while implementing storage and retrieval independently. Trademark and domain availability have not been checked.

Administration starts a public-web crawl by default. The crawl API keeps a job on the seed host unless `allowExternal` is true. [Issue 106](https://github.com/bolorundurowb/hearth-search/issues/106) tracks the open-web crawl. Each job has an [operator page budget](features/crawl-administration.md#crawl-budget). Issue 82 tracks capacity measurements.

The [Phase 0 source audit](phase-0/ghostsearch-audit.md) inventories the upstream schema, routes, ranking logic and dependencies. GhostSearch has no declared licence. Hearth Search will implement the required behaviour independently unless compatible reuse permission is established.

### Architectural decisions

| Area | GhostSearch documented approach | Hearth Search design |
|---|---|---|
| Runtime | Python, FastAPI | .NET 10, ASP.NET Core Minimal APIs |
| Crawling | Threaded breadth-first crawler | Durable domain-aware frontier and asynchronous fetch pipeline |
| Persistence | Local SQLite | Embedded Turso Database engine with verified concurrent writes and bounded synchronous database workers |
| Retrieval | SQLite inverted index | Dedicated local Lucene.NET index, rebuildable from Turso |
| Ranking | TF-IDF, PageRank, freshness | BM25 field scoring and top-K reranking with authority and freshness |
| Index refresh | Crawl followed by index build | Incremental, near-real-time refresh with durable change tracking |
| Deployment | Python scripts and web application | Modular monolith, container or native executable |

## 2. Solution and responsibilities

The target layout includes planned container files and publishing workflows.

```text
HearthSearch.slnx
Dockerfile
.dockerignore
compose.yaml
.github/workflows/
  ci.yml
  publish-container.yml
src/
  HearthSearch.Api/              HTTP endpoints, static web assets, composition root
  HearthSearch.Core/             domain models, contracts and configuration
  HearthSearch.Crawling/         frontier, HTTP fetch, extraction and deduplication
  HearthSearch.Infrastructure/  Turso access, migration, external search provider
  HearthSearch.Indexing/         Lucene index maintenance, PageRank worker
  HearthSearch.Search/           parsing, retrieval, ranking, snippets, autocomplete
tests/
  HearthSearch.UnitTests/
  HearthSearch.IntegrationTests/
  HearthSearch.Benchmarks/
```

Core has no infrastructure dependency. Crawling, Indexing and Search consume Core contracts. Infrastructure implements data and provider contracts. API assembles modules and hosts background workers. Use typed options, cancellation tokens, structured logging, OpenTelemetry and dependency injection.

```mermaid
flowchart LR
    UI[Web UI] --> API[ASP.NET Core]
    API --> FRONTIER[Durable crawl frontier]
    FRONTIER --> FETCH[Async fetch workers]
    FETCH --> PARSE[CPU extraction workers]
    PARSE --> WRITE[Batched persistence]
    WRITE --> DB[(Turso)]
    DB --> OUTBOX[Durable index changes]
    OUTBOX --> INDEX[Lucene index worker]
    INDEX --> LUCENE[(Local Lucene index)]
    API --> SEARCH[Search and ranking]
    SEARCH --> LUCENE
    SEARCH --> LIVE[Live search provider]
    DB --> GRAPH[PageRank computation]
    GRAPH --> DB
```

## 3. Turso persistence

Use embedded Turso Database as the authoritative data store, with the official `Turso.Data.Sqlite.Provider` version 0.8.3 and its pinned managed and native dependencies. The [Phase 0 feasibility experiment](phase-0/turso-feasibility.md) verified concurrent reads and overlapping MVCC writes on Windows x64, atomic document/outbox writes, rollback, idempotent replay and conflict recovery. The [mixed workload benchmark](features/mixed-workload.md) exercises the provider on Linux amd64. Linux arm64 requires runtime validation before release.

The embedded provider executes database calls synchronously. This is an accepted architectural trade-off. Keep the crawler, API and indexer asynchronous by submitting database work to independently bounded read and write queues serviced by dedicated database threads. Await queue admission and completion at the calling layer. Avoid executing blocking database work on request or general thread-pool threads. Start with four write workers and two read workers based on the experiment; measure and tune under the full application workload.

The [transactional persistence feature](features/transactional-persistence.md) implements bounded document read and write workers, atomic batches, conflict retries and repeatable fixture imports. The writer contention seen in early benchmarks came mainly from `AUTOINCREMENT` on `index_changes`, which migration 3 removes.

Each database work item owns its connection and transaction on its worker thread. Enable MVCC, use explicit `BEGIN CONCURRENT` for writes, and open a fresh non-pooled connection for each conflict retry. Retry the entire idempotent transaction with bounded backoff and jitter. Apply backpressure through both item and byte limits. Cancel queued work before execution and check cancellation between bounded operations and retry attempts. A running native call cannot be reliably interrupted, so keep operations small, allow active transactions to finish or roll back safely, and avoid acknowledging accepted work before a durable commit. Shut down by stopping admission, draining bounded work within the deadline and recovering outstanding durable work at restart.

### Proof of concept and implementation acceptance

- Demonstrate independent concurrent readers and overlapping MVCC writers with bounded concurrency, parameter binding and transaction/rollback integrity (verified in Phase 0).
- Validate pre-execution cancellation and document native in-flight cancellation limits (verified in Phase 0). Implement bounded queues, dedicated workers and asynchronous caller-facing completion in Phase 1.
- Use stable keys and document versions, test conflict retries, uniqueness, atomic page-plus-outbox writes and lost-acknowledgement recovery (committed replay verified in Phase 0; RecoveryTests and IndexWorkerTests now stop real processes at these points).
- Measure p50/p95/p99 latency, throughput, memory and errors under realistic batches. Repeat on deployment platforms and during mixed application workloads.

### Logical schema

The [database schema and migrations feature](features/database-schema.md) implements the initial schema. Turso requires an exclusive transaction for schema DDL; ordinary data writes use concurrent transactions.

| Table | Key data and access pattern |
|---|---|
| documents | ID, unique canonical URL, host, content and metadata, fetch timestamps, content hash, version, policy state |
| crawl_frontier | Unique URL, job, priority, due time, status, lease expiry, attempt count |
| crawl_jobs | Seed configuration, scope, limits, status, statistics |
| links | Source document, destination URL or ID, unique source/destination pair |
| media | Document ID, kind, URL, alt/title, dimensions and metadata |
| index_changes | Monotonic event ID, document ID, version, operation, durable processing state |
| search_authority | Document ID, score, generation, computation timestamp |
| query_events | Query, result count, timing, optional click information with configurable retention |
| schema_migrations | Applied migration identifier and checksum |

Use relational indexes on canonical URL, due frontier state, document version, links in both directions and unprocessed change events. Keep large bodies out of unnecessary projections. Use parameterised statements, explicit transactions, connection isolation and cancellation. Batch by both row count and bytes with an elapsed-time flush bound. Make retries idempotent by stable keys and document versions. Metrics and benchmark results determine writer concurrency and batching settings.

## 4. Continuous crawling pipeline

1. Normalise seed URLs and insert them into the durable frontier.
2. Fairly lease due URLs by host and priority, with per-job limits and expired-lease recovery.
3. Fetch with IHttpClientFactory, bounded global concurrency, per-host rate and concurrency limits, robots.txt and conditional requests.
4. Extract text, headings, lists, metadata, favicons, images, videos and outbound links with AngleSharp.
5. Compute exact hashes and SimHash, assigning canonical identity and suppressing near duplicates consistently.
6. Persist document, links, media and index-change event in one transaction, then complete the frontier lease.
7. Schedule eligible links and refreshes using depth, authority, age and previous outcomes. A public-web job follows eligible public links onto other hosts.

Use bounded Channel<T> instances for transient handoffs. Channel wait propagates backpressure. Keep recoverable work in Turso so crashes never lose accepted URLs. Separate I/O-bound tasks from CPU-bound extraction and hash work, with configurable CPU parallelism. A checkpointed job can pause, cancel or resume. Use timeouts, bounded retries with jitter, Retry-After handling and a failed-work state for persistent problems. A 304 updates crawl metadata without unnecessarily indexing unchanged content.

For crawler access, validate allowed schemes and destinations, enforce configured scope across redirects, reject private/loopback/link-local destinations by default for public crawling, and validate resolved destinations at connection time. Permit explicitly configured internal sites only through a deliberate allowlist. Limit response size and redirect depth.

## 5. Dedicated search index

Use Lucene.NET with a persistent index directory on fast local storage. Version 4.8 remains a beta release series. The [index schema and compatibility feature](features/lucene-index-schema.md) pins 4.8.0-beta00018 and verifies it on .NET 10 with persistent-index tests and a synthetic 10,000-document workload. Use a long-lived writer and shared reader/searcher lifecycle. Let Lucene manage segments and merges. Configure explicit BM25Similarity and field-specific analysers and boosts.

Index document ID/version, normalised URL, host, file extension, title, headings, body, language, media metadata, PageRank and updated date. Store enough display data and snippet fields to avoid routine Turso reads during search. Use exact fields for filters and suitable numeric fields for rank signals.

### Consistency and recovery

Use Turso as the authoritative document repository. In the document transaction, also append an index change. The worker processes changes in bounded batches, uses stable document IDs to upsert or delete, and commits Lucene before acknowledging the events in Turso. If a crash occurs before acknowledgement, replay the idempotent operation. Reject stale versions, including stale deletion events. Searcher refresh and durable commit have independent intervals. Acknowledgement requires durable commit.

Administrators can [inspect and remove a stored page](features/lucene-index-schema.md#inspect-and-remove-a-page) by URL. Removal checks the document ID and version and records the delete in the same transaction.

Report the active generation, schema and analyser versions, indexing lag, last durable checkpoint and counts of stale and failed events. To [rebuild the index](features/lucene-index-schema.md#rebuild-and-loss-recovery), scan versioned documents into a separate directory and replay pending events up to the latest sequence sampled after the scan. Publish the committed generation atomically. Let queries on the previous generation finish before releasing its files. If the index is lost, repeat the scan from Turso.

Deploy one application instance per local index initially. Future replicas each require their own synchronised index or an explicit index service.

## 6. Query processing and ranking

- Parse and escape supported operators, including site:, filetype:, quoted phrases and exclusion terms. Preserve existing response semantics after source review.
- Retrieve a bounded candidate set using BM25, boosted title and heading matches, language and exact filters.
- Rerank candidates using normalised authority, freshness and targeted phrase boosts. Tune weights against relevance judgments; do not mix raw score scales blindly.
- Generate snippets only for final page results, including highlight markup and procedural list snippets.
- Use indexed vocabulary and bounded fuzzy candidates for spelling suggestions. Combine query history, headings and vocabulary for autocomplete. Rank vocabulary completions with an in-memory weighted finite-state transducer rebuilt from the published index. Suggest next words from bounded two-word and three-word counts over a sample of indexed pages.
- Index image and video metadata for their respective result surfaces. Apply SafeSearch filtering consistently.
- Implement bounded pagination, stable tie breaking and a consistent result snapshot or cursor when needed.
- Key bounded caches by normalised query, filters, page, source and index generation; use generation-aware expiry. Avoid leaking queries across privacy scopes.

PageRank runs periodically over a consistent link-graph snapshot on a background worker. Publish completed generation scores atomically and reindex affected rank fields in batches. Evaluate sparse adjacency arrays and bounded computation budgets as the graph grows.

## 7. Live web search

The [external engine adapter](features/search-api.md#choosing-a-live-provider) implements ILiveSearchProvider for web, image and video results through a privately operated SearXNG gateway. Authorise engines individually in deployment configuration. [Provider administration](features/search-api.md#manage-external-providers) can disable and restore those engines. A state change invalidates previous forwarding consent. Keep live search optional with timeouts, cancellation, concurrency limits and circuit breaking.

Support local-only, live-only and blended modes. Normalise URLs and deduplicate, combine rankings predictably, retain source labels and provide local results on upstream failure. Make live query forwarding user-configurable because it sends query text to an external service.

## 8. Web API and frontend

Build a standalone Angular single-page application using TypeScript, the Angular ahead-of-time compiler, standalone components, Angular Router, Signals for local reactive state, RxJS for asynchronous request flows and Angular HttpClient for typed REST integration. Use semantic HTML and CSS with the supplied Hearth Search branding and theme tokens. Lazy-load administration routes to keep the initial search experience lightweight.

Use the pinned versions in the [frontend guide](features/web-frontend.md). Commit the npm lockfile, use reproducible builds and audit frontend dependencies and redistributed assets. Serve the compiled browser assets from ASP.NET Core with same-origin API requests and client-route fallback that preserves API and health endpoint handling. Node.js is required for development and build stages only. See the [frontend feature plan](features/web-frontend.md), [approved offline prototype](design/hearth-search.html) and [interface design prompt](frontend-design-prompt.md).

Keep published search response fields and routes stable. See the [current request contracts](features/search-api.md).

| Method | Route | Purpose |
|---|---|---|
| GET | /api/search | Web, images, videos and source selection |
| GET | /api/autocomplete | Query suggestions |
| POST | /api/crawl | Create a durable crawl job, return 202 and job ID |
| GET | /api/crawl/{id} | Job state and counters |
| POST | /api/crawl/{id}/cancel | Cancel job |
| GET | /api/crawl | Instance health and a filtered page of jobs |
| GET | /api/crawl/{id}/progress | Visits, next due time and recent failures |
| PUT | /api/crawl/{id}/schedule | Change interval, scope and exclusions |
| POST | /api/crawl/{id}/pause and /resume | Pause or resume job |
| POST | /api/crawl/preview | Test a URL against a proposed scope |
| GET | /api/configuration | Effective instance settings for administrators |
| PUT, DELETE | /api/configuration/defaults | Save or reset [new crawl defaults](features/crawl-administration.md#instance-settings) |
| POST | /api/index | Rebuild or refresh index |
| GET | /api/index/status | Generation, progress, indexing lag |
| POST | /api/click | Optional click telemetry |
| GET | /health/live | Process status |
| GET | /health/ready | Search readiness and dependency health |

[Require operator access](features/access-control.md) for administration and optionally require sign-in for search. Keep account roles in deployment configuration and revoke sessions on restart. Protect administrative operations, enforce input and job limits, and sanitise extracted content and highlighted snippets. Stream progress through polling initially; add SSE only if needed. GhostSearch routes and response shapes are not supported.

## 9. Initial operating settings

These are starting points for measurement, not fixed production requirements.

| Setting | Starting value |
|---|---:|
| Global fetch concurrency | 16 |
| Per-host concurrency | 2 |
| Parse workers | min(4, logical CPU count) |
| Bounded stage capacity | 256 items, additionally byte-limited |
| Database batch | 100–250 records, capped by bytes and 250 ms |
| Refresh interval | 1 second |
| Durable index commit | 5 seconds or bounded event count |
| Ranking candidate count | 200 |
| Result page size | 10 |
| Crawl refresh interval | 30 days |

Secrets come from environment variables or secret stores. Run with a persistent Lucene index volume, configurable Turso location, graceful shutdown and restart recovery. On shutdown, stop acquiring new leases, drain within a deadline and persist remaining work for restart.

## 10. Container packaging and registry publishing

### Container image

Deliver a root Dockerfile, .dockerignore and compose.yaml as part of the application. Build a single OCI image with a multi-stage Dockerfile using Node.js for the Angular production build, the .NET 10 SDK for restore and publish and the ASP.NET Core runtime for execution. Include the compiled Angular browser assets in the application publish output. Use a glibc-based Linux runtime initially to maximise compatibility with Turso native libraries. Publish release builds for Linux amd64 and arm64, verifying Turso client and Lucene.NET compatibility on both platforms.

- Run as an unprivileged application user, listen on port 4327 and use an exec-form entrypoint for graceful signal handling.
- Include compiled application, static assets and required native libraries. Exclude source, test fixtures, database files, tokens and local indexes.
- Store persistent Lucene data under /data/index and embedded Turso database files under /data/db. Mount a named volume at /data with suitable ownership.
- Configure the embedded database path at runtime. Never bake credentials into images or build arguments.
- Provide /health/live and /health/ready endpoints and a container health check using an available runtime probe utility.
- Initialise migrations idempotently, wait for readiness and handle graceful shutdown, flushing durable index changes and releasing crawl leases.
- Support configurable memory, CPU, fetch concurrency and indexing settings. Document single-writer local index volume ownership, and allocate separate volumes for independently running instances.

Illustrative compose.yaml (replace the registry namespace with the actual publishing account):

```yaml
services:
  hearth-search:
    image: ghcr.io/OWNER/hearth-search:latest
    ports:
      - "4327:4327"
    environment:
      ASPNETCORE_HTTP_PORTS: "4327"
      Database__Path: /data/db/hearth.db
      Indexing__Path: /data/index
    volumes:
      - hearth-data:/data
    restart: unless-stopped
volumes:
  hearth-data:
```

Use the embedded Turso connection configuration and persist /data/db. The application constructs the local provider connection from the configured database path. The Docker Hub image uses docker.io/DOCKERHUB_USERNAME/hearth-search with the identical configuration.

### GitHub Actions workflows

Implement two workflows under .github/workflows.

| Workflow | Triggers | Responsibilities |
|---|---|---|
| ci.yml | Pull requests and pushes to master | Restore locked dependencies, build Release, run unit/integration tests, build Docker image and smoke-test startup, health and search; no registry publication |
| publish-container.yml | SemVer version tags, for example v1.2.3, and manual dispatch for validated versions | Run CI gates, build multi-platform image, scan, publish identical manifest to GHCR and Docker Hub, verify both digests and pullability |

The publishing workflow should use a protected release environment and serialise publication to prevent overlapping tag updates. Use Docker Buildx, Docker Metadata Action for tags/OCI labels, registry login action, and BuildKit cache. Pin workflow actions to verified commit SHAs during implementation. Test the exact per-platform images before publishing the manifest, on native runners or supported emulation. Generate SBOM and build provenance for both images.

Registry destinations:

- GHCR — ghcr.io/<github-owner>/hearth-search
- Docker Hub — docker.io/<dockerhub-namespace>/hearth-search

The same release build must supply both destinations. Publish the versioned manifest to both registries, verify their digests, then update mutable aliases. If either registry fails, leave existing stable aliases untouched where possible and allow a retry with the same versioned image. Do not overwrite an existing version with a different digest.

### Tag policy

| Tag | Example | Policy |
|---|---|---|
| Exact SemVer | 1.2.3 | Immutable release version |
| Minor alias | 1.2 | Latest stable patch in minor series |
| Major alias | 1 | Latest stable release in major series |
| Stable alias | latest | Latest stable release only |
| Prerelease | 1.3.0-rc.1 | Exact prerelease; never move stable aliases |
| Commit | sha-abcdef0 | Traceability to the source revision |

Initial GitHub repository configuration:

- GHCR uses the workflow GITHUB_TOKEN with contents: read and packages: write on the publishing job. Link the package to the source repository and configure its visibility deliberately.
- Docker Hub uses repository variable DOCKERHUB_USERNAME (or a configured organisation namespace) and secret DOCKERHUB_TOKEN with push permission for the hearth-search repository.
- Pull-request builds use read-only permissions and no registry credentials.
- Configure repository-scoped release concurrency and retain a release report with the image names, digests, platforms, tags, SBOM and test results.

### Deployment acceptance

- Both registries contain the same verified multi-platform image manifest for a release.
- Linux amd64 and arm64 containers start as a non-root user and pass health and functional smoke tests.
- A fresh deployment starts from a documented compose command; existing crawl state and index survive container recreation.
- Upgrade from the previous release preserves compatible persistent data; rollback uses an explicit prior image version and a compatible database schema or documented backup restoration procedure.
- Credentials are absent from image layers, build output and published artifacts.

## 11. Delivery phases

Phase 8a covers [first-run setup and crawl management](features/crawl-administration.md). Store each job's schedule with the crawl, keep a short failure history without full URLs and apply exclusions to work that is already queued. Administration can start a public-web crawl from several seeds.

Phase 8b covers the [search experience](features/web-frontend.md#search-preferences-and-privacy). Keep personal search lists on the device, apply advanced filters before ranking and store optional result reports separately from search telemetry. The [reports API](features/search-api.md#result-reports) defines submission limits, access and expiry.

Phase 9 covers administration and observability. [Operator alerts and audit history](features/operator-alerts.md) record administrative outcomes and track acknowledgement and recovery of crawl and index incidents. [Search analytics](features/search-analytics.md) keeps opt-in daily totals of search volume, latency, zero-result searches and clicks without queries, addresses or visitor details.

| Phase | Tasks and exit condition | Estimate |
|---|---|---:|
| 0 | Inventory source, licence, schema and API. Select supported Turso client and validate concurrency. | 1–2 days |
| 1 | Set up solution, CI, migrations, storage contracts, database and telemetry. Validate a transactional import. | 1–2 days |
| 2 | Build durable frontier, scheduler, async fetch, extraction, media and deduplication. Test restart and crawl policies. | 2–3 days |
| 3 | Implement outbox, Lucene schema, incremental writer and rebuild recovery. Prove concurrent index/search. | 2–3 days |
| 4 | Implement search operators, BM25, PageRank, freshness, two-stage ranking, snippets and media search. | 2–3 days |
| 5 | Integrate API, Angular frontend, autocomplete and live provider. Pass frontend build, interaction and API contract tests. | 1–2 days |
| 6 | Benchmark, tune, test recovery and document configuration. | 2–3 days |
| 7 | Package Docker image, build CI and dual-registry release workflows, test both architectures and perform release dry run. | 1–2 days |

**Estimate:** 12–20 working days for one experienced developer, conditional on Turso client availability.

## 12. Rollout

Hearth Search starts with an empty database and fills it by crawling. The intended crawl starts from seed URLs and continues across eligible public hosts until the operator budget is reached. Importing GhostSearch data is out of scope. A single instance cannot hold the entire internet.

1. Back up the database before each upgrade. Schema migrations run at start-up.
2. Check readiness and index status after the upgrade. Rebuild the Lucene index from the database when required.
3. To roll back, restore the backup together with the previous application version.

## 13. Performance verification

Measure Hearth Search directly using representative workloads at 10k, 100k and, when practical, 1m documents. Include common and rare queries, filters, phrase search, media and active crawling. Record CPU, RAM, disk, index size, network requests, queue depth, Turso contention and index lag. Avoid live provider latency in local search benchmarks.

Provisional targets on a documented reference machine (4 vCPU, 8 GB RAM, SSD, 100k documents):

- Warm local search p95 <= 100 ms at 20 queries/second while indexing.
- Committed crawl-to-search lag p95 <= 5 seconds during steady ingestion.
- Measure sustained crawl throughput across multiple domains under documented crawl limits.
- No lost accepted URLs or acknowledged index events after injected restart.
- No unbounded queue growth or memory growth during a one-hour mixed workload.
- Measure relevance using NDCG@10 and recall@10 on labelled queries.

These are acceptance targets, not measured results. Report hardware, workloads and absolute measurements, and revise targets using evidence.

## 13.1 Licensing and dependency compatibility

Hearth Search is licensed under AGPL-3.0-only. The planned direct dependencies have compatible upstream licences, subject to verification of the exact package versions and their dependency graphs.

| Component | Upstream licence | Source |
|---|---|---|
| .NET / ASP.NET Core | MIT | [.NET licensing](https://github.com/dotnet/core/blob/main/license-information.md) |
| Turso engine | MIT | [Turso licence](https://github.com/tursodatabase/turso/blob/main/LICENSE.md) |
| Official Turso .NET bindings | MIT (upstream project) | [Bindings](https://github.com/tursodatabase/turso/tree/main/bindings/dotnet) |
| Lucene.NET | Apache-2.0 | [Lucene.NET licence](https://github.com/apache/lucenenet/blob/master/LICENSE.txt) |
| AngleSharp | MIT | [AngleSharp repository](https://github.com/AngleSharp/AngleSharp) |
| OpenTelemetry .NET | Apache-2.0 | [OpenTelemetry licence](https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/LICENSE.TXT) |

The Phase 0 experiment resolved and verified the Turso NuGet package graph at version 0.8.3. CI checks the [dependency review record](../scripts/dependency-licenses.json) after a locked restore. Verify dependencies linked into native libraries and all redistributed assets before release. Review all direct and transitive packages, frontend resources, build tools and redistributed container components. Record package versions, SPDX identifiers, licence texts and obligations. CI must flag unknown or incompatible licences and require resolution before merge. Review external live search provider terms independently of software licensing.

Preserve all required third-party notices, provide corresponding source for distributed releases, and include a prominent version-specific source offer in the web UI in accordance with AGPL-3.0 section 13. GhostSearch copyright and reuse permissions must be established before incorporating its materials.

## 14. Risks and decisions to validate

| Risk | Mitigation |
|---|---|
| Turso engine/client lacks required production support | Embedded provider validated on Windows; verify Linux runtime support and repeat concurrency/recovery tests |
| Lucene.NET prerelease compatibility | Pin version, exercise .NET 10, upgrade only after regression and benchmark runs |
| Dual storage consistency | Transactional outbox, durable acknowledgement, version-aware replay and rebuild testing |
| Blocking database I/O | Dedicated bounded workers, small batched transactions, stored display fields and local search path |
| Live provider availability | Optional isolated provider with timeout and local fallback |
| Relevance regressions | Fixed corpus and labelled query evaluation |
| Unknown repository licence or schema | Review source and permissions before copying or distributing existing assets or code |
| Open-web crawl exceeds one machine | Keep an operator page or storage budget, host politeness, robots rules and destination checks. Measure capacity in #82. Do not claim a complete copy of the internet. |

## 15. Definition of done

- [ ] C# application runs with Turso as authoritative persistent data store.
- [ ] Database concurrency, bounded worker queues, caller-facing asynchronous completion and cancellation behaviour verified with load and conflict tests.
- [ ] Continuous crawl and indexing with restart-safe durable jobs.
- [ ] Open-web crawl from seed URLs into a private local index, within an operator budget, as tracked in #106.
- [ ] Search continues while crawling, indexing and rebuilding.
- [ ] Web, image, video and supported query operators validated.
- [ ] Live provider supported or its remaining availability limitation documented.
- [ ] Performance targets tested and reported.
- [ ] Deployment, configuration, backup and recovery documented.
- [ ] Docker image and Compose deployment verified with persistent volumes.
- [ ] CI and GHCR/Docker Hub dual-registry publication workflows implemented and tested.
- [ ] Hearth Search naming and icon integrated into the frontend.
- [ ] Direct and transitive dependency licences verified, required notices included, and AGPL source availability validated in web and container releases.

## References

- [GhostSearch source repository](https://github.com/GotSunny/GhostSearch)
- [Turso database and cloud options](https://docs.turso.tech/introduction)
- [Turso Cloud engines and availability](https://docs.turso.tech/turso-cloud)
- [Lucene.NET architecture](https://lucenenet.apache.org/quick-start/introduction.html)
- [Lucene.NET releases](https://lucenenet.apache.org/download/download.html)



- [Docker multi-registry publishing](https://docs.docker.com/build/ci/github-actions/push-multi-registries/)
- [Docker multi-platform builds](https://docs.docker.com/build/ci/github-actions/multi-platform/)
- [GitHub Container Registry authentication](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-container-registry)
