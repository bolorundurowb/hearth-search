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

Payload sizes count UTF-8 text and numeric fields, excluding managed object and provider overhead. At default settings each admitted queue can contain up to 16 MiB of payload plus active work. Producers must also bound their own outstanding calls and input buffers. Disposing the service stops admission and drains accepted work. Full shutdown deadline and sustained-load recovery tests remain follow-up work.

## Fixture import

DocumentImporter accepts an enumerable of ImportDocument records with a canonical HTTP(S) URL, title, body, explicit positive version and Unix-millisecond timestamps. The importer hashes the canonical URL with SHA-256 to produce a stable ID and hashes the body for content identity. The caller must supply consistently canonicalised URLs, and subsequent imports must retain the same URL and increase the version when content changes. Existing documents with independently assigned IDs need an explicit identity mapping before import.

The importer flushes when the next record would exceed the row or byte bound, when the elapsed interval is reached between input records, and at end of input. Oversized records are rejected. Each committed batch is independent, so an interrupted import can restart from the beginning without duplicate documents or events. Input enumeration is synchronous and intended for finite fixtures; an asynchronous crawler aggregation pipeline will implement its own timed flush. ImportResult reports records read and records written. Full legacy database mapping is planned separately.

## Verification

Integration tests cover fixture replay and newer versions, whole-batch rollback on a uniqueness violation, concurrent queued readers and writers, batch limits, pre-cancellation and API startup migration. The Release test suite passed on Windows x64.

Run the synthetic persistence benchmark from the solution root:

~~~sh
dotnet run --project tests/HearthSearch.Benchmarks -c Release --no-build --no-restore
~~~

Windows x64, .NET 10.0.16, 20 logical processors, 160 batches of 100 documents with 1 KiB bodies, four writer workers:

| Metric | Result |
| --- | ---: |
| Document/outbox pairs | 16,000 |
| Elapsed | 21.763 s |
| Documents per second | 735.2 |
| Batch p50 / p95 / p99 | 361.88 / 1152.89 / 3436.73 ms |
| Private process memory at end | 61,542,400 bytes |

The initial benchmark with 12 short retries exhausted its conflict budget. The recorded run uses the bounded exponential retry policy and completed every pair. This workload includes the full relational schema and indexes, unlike the feasibility experiment. Contention remains significant at four writers; tune worker concurrency and batch size against realistic mixed workloads before release. Further recovery and Linux-platform testing are outstanding.
