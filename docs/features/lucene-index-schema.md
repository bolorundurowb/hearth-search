# Lucene.NET index schema and compatibility

Turso owns document identity and content. Hearth Search builds a local Lucene.NET 4.8.0-beta00018 index on .NET 10 for fast retrieval. Core defines `IndexedDocument` and `IndexedMedia` so callers can supply content and read display data without depending on Lucene.

See [the schema](https://github.com/bolorundurowb/hearth-search/issues/13), [generation switching](https://github.com/bolorundurowb/hearth-search/issues/16) and [recovery tests](https://github.com/bolorundurowb/hearth-search/issues/17) for the original requirements.

## Schema

Schema and analyser version 1 are persisted in Lucene commit metadata. A directory with missing or incompatible metadata is rejected so the caller can rebuild into another directory from the authoritative store. The current schema uses the following field names.

| Field | Index representation | Stored data |
| --- | --- | --- |
| id | Exact term, sorted doc values | Stable document ID |
| version | Int64 range, numeric doc values | Positive document version |
| url | Exact canonical URL | URL for result display |
| host | Exact lowercase IDN host | Host |
| filetype | Exact lowercase extension without dot, derived from URL path | Extension |
| title | Analyzed text | Title |
| headings | Multi-valued analyzed text | Headings |
| body | Analyzed text | Body for snippets |
| language | Exact lowercase language code | Language |
| media_kind | Multi-valued exact lowercase kind | |
| media_url | Multi-valued exact URL | |
| media_text | Multi-valued analyzed media title and alt text | |
| media_metadata | | JSON per media item (kind, URL, title, alt text, dimensions, optional thumbnail URL and duration) |
| favicon | | Optional favicon URL |
| authority | Double range, double doc values | Nonnegative finite authority score |
| updated_at | Int64 range, numeric doc values | Unix-millisecond update timestamp |

Text fields use StandardAnalyzer with an empty stop-word set to preserve phrase terms across languages. Exact fields use keyword analysis and index their original normalised values as single terms. Both writer and each acquired searcher use explicit BM25Similarity with the Lucene defaults. Query-time field weights, item-level media matching and SafeSearch are described in [local search](local-search.md). Field names are defined in Core so that Search can use them without depending on Indexing.

## Lifecycle and integration

The API registers one LuceneSearcherSource singleton managing LuceneIndex instances using IndexingOptions.Path (default data/index). The index opens an NIOFSDirectory, which reads files by position instead of mapping them into memory. Lucene.NET tracks every copy of a memory-mapped input, and under sustained indexing this tracking caused long garbage collection pauses. See the [mixed workload](mixed-workload.md) for the comparison. The index owns a long-lived IndexWriter, analyser and SearcherManager. Upsert replaces a document by stable ID, and Delete removes it by ID. Commit makes writes durable. Refresh publishes an independent near-real-time reader snapshot; it does not commit data. An initial empty commit creates the schema metadata.

Search executes a synchronous callback with an acquired IndexSearcher and releases it in a finally block. An overload also supplies the snapshot generation, which increases when a refresh publishes changes and is used to invalidate cached responses. It is not stable across restarts. Callers materialise results within the callback and must not retain the searcher or its reader. A refreshed searcher can coexist with active queries on the previous reader. Dispose waits for current operations, closes the searcher manager and discards uncommitted writes through writer rollback. The caller must explicitly commit before durable acknowledgement. Lucene enforces a single writer per directory.

## Incremental indexing

The API runs one IndexWorker after migration. It reads pending changes in sequence order on a dedicated Turso worker. Database BatchSize caps rows and MaximumBatchBytes limits estimated title and body bytes, allowing one oversized document for progress. Media is loaded separately in the same transaction. The latest recorded version fences older upserts and deletes, including previously acknowledged versions.

Indexing RefreshInterval controls reader visibility. CommitInterval controls durability. The worker commits earlier when MaximumUncommittedChanges changes are waiting, and again at shutdown. Between commits it keeps applying new changes, so they become searchable without waiting for the disk. Only committed changes receive processed_at timestamps, which are written in bulk. An interruption between commit and acknowledgement repeats stable-ID updates on restart. A failed batch stays pending and retries after one second. Persistent failures block later changes.

Use `GET /api/index/status` to check the active directory, Lucene commit number, schema and analyser versions, last acknowledged sequence and most recent pending count. Commit numbers apply within one directory. Stale event and failure counts reset when the process restarts. During a rebuild, the status shows how many documents the worker has scanned. The final count remains available until the next rebuild.

## Inspect and remove a page

In **Administration → Search index**, enter the full URL and choose **Inspect URL**. The lookup uses the crawler’s URL normalisation and reads the authoritative Turso record, including pages still waiting for indexing. It makes no network request. Check the canonical address, title, version and dates before choosing **Remove page**. Confirm the address in the dialogue. There is no undo.

A later crawl can add the page again. Follow **Manage crawl exclusions** to **Sites** and [edit each relevant schedule](crawl-administration.md#site-schedules) first. Exclude a path prefix or a host. A host exclusion also covers its subdomains. If an exclusion would block a seed, cancel the job and create one with a different seed. Removing a document leaves crawl queues and budgets unchanged.

Both endpoints require [operator access](access-control.md) and return uncached responses. URLs travel in JSON request bodies. Avoid logging those bodies.

| POST endpoint | Request and result |
| --- | --- |
| `/api/index/inspect` | Send `url`. Returns the canonical URL, ID, title limited to 300 characters, version as a decimal string and fetch and update times in Unix milliseconds. A missing record returns 404. |
| `/api/index/remove` | Send the returned `url`, `id` and `version`. A changed or missing record returns 409. Inspect again before deciding whether to retry. A 202 confirms database removal and requests an index refresh. |

The transaction removes the page, media, outgoing links and authority scores, clears document references and records a versioned delete. Destinations that lost anchor text receive new versions and index changes. Incoming links retain their destination URLs. Search results can lag until replay. Rebuilding from the database preserves removal. This operation does not erase backups or references in other pages.

If a request times out, inspect again. For a growing backlog, check the failure count, logs, free space and permissions. Apply pending changes before requesting a rebuild. A rebuild conflict means another request is queued or running. Follow **Diagnostics** for the generation, checkpoint, scanned pages and superseded changes. See [operations](../operations.md#monitoring).

For [issue 60](https://github.com/bolorundurowb/hearth-search/issues/60), `ConfirmedRemovalSurvivesReplayAndRebuild` verifies stale confirmation, the delete event, anchor updates and a rebuild scan after acknowledgement. The browser suite covers protected access, dismissal and confirmation by keyboard, and inspection in both themes at 360 and 1280 pixels.

## Rebuild and loss recovery

Create an empty file named REBUILD in the configured index root to request a rebuild. The worker checks between batches. Requests coalesce until it removes the file. Keep the root writable and exclusive to one application process. Authorised operators can also select **Rebuild** in **Search index**.

On first start, upgrade from a flat index, or restart with a missing active index, the service records the request before opening Lucene. An existing compatible flat index remains searchable during migration. Without a usable prior snapshot, queries see an empty index until activation. For damaged or incompatible files, stop the service, move the index root aside and restart with the authoritative database intact.

The single index worker scans Turso by document ID up to the initial maximum ID. Each bounded transaction loads current content and media and excludes rows covered by newer delete events. Crawling can continue. After the scan the worker samples the outbox high watermark and replays pending events through it in bounded batches using the normal version checks. Acknowledgements pause during the rebuild, so changes behind the scan cursor stay available. Normal indexing resumes with idempotent replay and handles later changes.

The worker commits and refreshes a separate directory before replacing CURRENT by same-directory rename. New queries then use the new snapshot. Existing queries keep their original reader until release. The query analyser lives across switches. Failed builds leave the request for retry. A restart after publication but before request removal can repeat the build safely. Allow disk space for both generations and pending changes. Retired managed generations are removed after readers drain. The original flat files and directories orphaned by abrupt termination can remain on disk. Check CURRENT before offline cleanup.

Tests hold a reader through activation, cancel a candidate, reopen the published generation, restore acknowledged data after index loss and exit a child process after commit before acknowledgement. They also exercise stale updates and deletes with single-row batches.

A later Windows x64 Release run during recovery testing processed 10,000 documents including commit and refresh in 1.364 seconds (7,331 documents/s), with p95 of 0.025 ms for 500 top-ten queries. This measures Lucene directly and excludes Turso scanning and generation switching.

## Dependency review

The [pinned Lucene.NET package](https://www.nuget.org/packages/Lucene.Net/4.8.0-beta00018) and [analysis package](https://www.nuget.org/packages/Lucene.Net.Analysis.Common/4.8.0-beta00018) both target .NET 8 and compatible frameworks. The .NET 10 solution restores and executes the net8.0 assemblies.

| Package | Exact version | Licence |
| --- | --- | --- |
| Lucene.Net | 4.8.0-beta00018 | Apache-2.0 |
| Lucene.Net.Analysis.Common | 4.8.0-beta00018 | Apache-2.0 |
| J2N | 2.1.0 | Apache-2.0 |
| Microsoft.Extensions.Configuration.Abstractions | 8.0.0 (indexing project only) | MIT |

The remaining resolved dependencies are already reviewed Microsoft.Extensions packages. The exact package manifests, packaged licence and notice texts, and lock-file hashes were checked. The two Lucene packages contain identical licence files and Apache notices. Retain [Lucene licence and bundled source notices](../licenses/lucene-net-license.txt), [Apache notice](../licenses/lucene-net-notice.txt) and [J2N licence](../licenses/j2n-license.txt) in distributions using these packages. Lucene's licence file also records upstream Unicode, Python, BSD and MIT material and other notices; retain the complete file. No new native libraries are introduced. Full redistribution auditing remains a release requirement.

## Verification and benchmark

Integration tests use temporary persistent directories and cover exact filters, tokenised text, stored media, numeric range and sort fields, explicit BM25, commit/refresh behaviour, rollback of uncommitted changes, reopening, reader snapshots during concurrent updates, foreign schema rejection and composition-root singleton registration.

The original schema verification run passed all 37 tests on Windows x64. To reproduce that benchmark, run the following command from the repository root.

~~~sh
dotnet run --project tests/HearthSearch.Benchmarks -c Release --no-build --no-restore -- --index
~~~

Windows x64, .NET 10.0.16, 20 logical processors, 10,000 synthetic documents with approximately 1 KiB bodies, one writer, one commit, one refresh, and 500 top-10 queries:

| Metric | Result |
| --- | ---: |
| Indexed documents | 10,000 |
| Ingestion including commit and refresh | 1.592 s |
| Throughput | 6,279.7 documents/s |
| Query p50 / p95 / p99 | 0.024 / 0.042 / 0.099 ms |
| Index bytes | 854,326 |
| Private process memory | 43,581,440 bytes |

The synthetic corpus is highly repetitive and compresses well. Query measurements exercise direct Lucene term retrieval on a warm index without API, reranking, Turso or crawling. The [mixed workload](mixed-workload.md) measures the complete application.
