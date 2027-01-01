# Transactional persistence and fixture import

A document and its pending index change must survive a restart together. [Issue 6](https://github.com/bolorundurowb/hearth-search/issues/6) adds this guarantee to the [database schema](database-schema.md).

## Storage contract

The API initialises the configured database before the host starts serving requests. It creates the parent directory and migrates on a dedicated thread. The composition root registers IAsyncDocumentStorage for dependency injection.

Use `FindByUrlAsync` to look up a canonical URL with a parameterised query. Pass a bounded batch of versioned `StoredDocument` records to `UpsertBatchAsync`. It returns the number of documents inserted or updated.

Each batch uses one `BEGIN CONCURRENT` transaction. A failure rolls back every document and index change in the batch. The store ignores equal or older versions, so callers can safely repeat a write after a lost acknowledgement. A unique constraint prevents two documents from sharing a canonical URL. Database workers can also use the synchronous operations directly.

Conflict retries repeat the entire batch using a fresh non-pooled connection. Retry only the provider's busy, locked or conflict errors, with up to 16 retries and bounded exponential backoff and jitter. Permanent errors propagate to the caller.

## Bounded workers and options

Read and write queues have separate dedicated workers. Each admitted operation is bounded by the configured payload limit. The channel waits asynchronously for capacity, and the caller awaits the worker result. Queued cancellation prevents native work. Running operations check cancellation between native calls and before commit; a native call already in progress cannot reliably be interrupted. A successful commit returns its result even if cancellation arrives during commit.

| Database setting | Default |
| --- | ---: |
| ReadWorkers | 2 |
| WriteWorkers | 4 |
| QueueCapacity (per queue) | 16 |
| BatchSize | 100 |
| MaximumBatchBytes | 1048576 |
| FlushInterval | 250 ms |

Payload sizes count UTF-8 text and numeric fields, excluding managed object and provider overhead. At default settings each admitted queue can contain up to 16 MiB of payload plus active work. Producers must also bound their own outstanding calls and input buffers. Disposing the service stops admission and drains accepted work. The `database.queue.items` metric counts operations that are waiting in the queues.

## Fixture import

DocumentImporter accepts an enumerable of ImportDocument records with a canonical HTTP(S) URL, title, body, explicit positive version and Unix-millisecond timestamps. The importer hashes the canonical URL with SHA-256 to produce a stable ID and hashes the body for content identity. The caller must supply consistently canonicalised URLs, and subsequent imports must retain the same URL and increase the version when content changes. Existing documents with independently assigned IDs need an explicit identity mapping before import.

The importer flushes when the next record would exceed the row or byte bound, when the elapsed interval is reached between input records, and at end of input. Oversized records are rejected. Each committed batch is independent, so an interrupted import can restart from the beginning without duplicate documents or events. Input enumeration is synchronous and intended for finite fixtures; an asynchronous crawler aggregation pipeline will implement its own timed flush. ImportResult reports records read and records written.

## Verification

Integration tests cover fixture replay and newer versions, whole-batch rollback on a uniqueness violation, concurrent queued readers and writers, batch limits, pre-cancellation and API startup migration. RecoveryTests kills the API process twice during a crawl and checks that every accepted page is stored and indexed. It also checks graceful shutdown, a restored backup and cancellation when the queue is full.

Run the synthetic persistence benchmark from the solution root. Add `-- --writers 2` to change the number of writers.

~~~sh
dotnet run --project tests/HearthSearch.Benchmarks -c Release --no-build --no-restore
~~~

Windows x64, .NET 10.0.16, 20 logical processors, 160 batches of 100 documents with 1 KiB bodies. The table shows documents per second before and after migration 3:

| Writers | Before | After |
| ---: | ---: | ---: |
| 1 | 521 | 2,406 |
| 2 | 536 | 7,160 |
| 4 | 429 | 8,071 |

Before the change, each new `index_changes` row also updated the shared `AUTOINCREMENT` counter. This took about 1.1 ms for each row and made concurrent writers conflict. Four writers remain the default. The [mixed workload](mixed-workload.md) covers Linux and the complete application.
