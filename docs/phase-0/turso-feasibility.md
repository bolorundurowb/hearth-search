# Turso .NET feasibility findings

Issue #3. Status: embedded concurrency verified; embedded asynchronous I/O and in-flight cancellation failed. Remote Turso engine verification remains pending. Do not select a production storage implementation until this decision is resolved.

## Reproduction

From the repository root, run:

```powershell
dotnet restore experiments/TursoFeasibility --locked-mode
dotnet run --project experiments/TursoFeasibility -c Release --no-restore
```

The original experiment uses the official managed provider and a disposable local database. It performs parameter binding, rollback, committed replay, a cancellation/async probe and a mixed workload with independent readers and writers. No external endpoint or secrets are used. The workload is synthetic and measures database operations, not end-to-end crawler or search throughput. A failed assertion exits nonzero. A failed run can leave its uniquely named temporary database for investigation.

## Package and platform inventory

All three resolved NuGet packages are version 0.8.3 and declare MIT, as verified from their restored Nuspecs and the committed lock file:

| Package | Relationship | License |
|---|---|---|
| Turso.Data.Sqlite.Provider | Direct | MIT |
| Turso.Data.Common | Transitive | MIT |
| Turso.Data.Native | Transitive | MIT |

The native package lists `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64` and mobile runtime assets. Only Windows x64 was executed here. Linux container support is still pending actual platform tests.

Package manifests identify exact upstream revision [607bff9fd0e547a25a97b3bf06e83bcc5d99d53c](https://github.com/tursodatabase/turso/tree/607bff9fd0e547a25a97b3bf06e83bcc5d99d53c). Its [MIT license](https://github.com/tursodatabase/turso/blob/607bff9fd0e547a25a97b3bf06e83bcc5d99d53c/LICENSE.md) and [third-party notices](https://github.com/tursodatabase/turso/blob/607bff9fd0e547a25a97b3bf06e83bcc5d99d53c/NOTICE.md) include MIT and Apache-2.0 terms compatible with AGPL-3.0. Preserve applicable license and copyright notices. The NuGet graph contains no other package dependencies; a complete audit of native Rust-linked dependencies and actual redistributed container contents remains required before release.

## Embedded tests and measurements

Windows x64, .NET runtime 10.0.16, Intel Core Ultra 7 265K (20 logical processors), native engine reports SQLite compatibility version 3.50.4. `PRAGMA journal_mode=mvcc` returned `mvcc`. Four writer threads each attempt forty 100-document transactions (1 KiB bodies); two readers interleave document/outbox joins. Each document has exactly one stable event ID. No network traffic.

| Metric | Explicit concurrent SQL, final run |
|---|---:|
| Expected documents/events including replay row | 16,001 each |
| Actual documents/events | 16,001 each |
| Completed batches / terminal errors | 160 / 0 |
| Conflict retries | 22 |
| Elapsed mixed workload | 0.948 s |
| Document throughput | 16,876.8/s |
| Write batch latency p50 / p95 / p99 | 16.771 / 26.067 / 109.121 ms |
| Read latency p50 / p95 / p99 (48 samples) | 11.168 / 59.299 / 103.756 ms |
| Private process memory at end | 114,245,632 bytes |

Two other explicit-concurrent runs reached all 16,001 documents and matching events, with 54 and zero retries, and no terminal errors. The ordinary provider transaction API with reused connections failed an earlier run (11,801 documents/outbox records, 42 terminal errors, including nested-transaction errors after conflict). The successful variant uses `BEGIN CONCURRENT`, commits explicitly, and opens a fresh non-pooled connection for each retry; it has bounded conflict retries. A deliberately rolled-back transaction left both tables empty. Replaying a successfully committed pair with the same IDs left exactly one document and one event. That models lost acknowledgement without injecting a process/network failure; real durability/failure injection is still pending.

## Asynchronous I/O and cancellation

Pre-cancelled async calls correctly threw cancellation. A recursive query with a 20 ms cancellation timer demonstrated that the embedded `ExecuteScalarAsync` call returned only after 568.6 ms, already completed, then produced the full result despite cancellation having been requested (574.1 ms total). An earlier run took 621.8 ms before returning and also ignored the in-flight cancellation.

The pinned [SqliteCommand implementation](https://github.com/tursodatabase/turso/blob/607bff9fd0e547a25a97b3bf06e83bcc5d99d53c/bindings/dotnet/src/Turso.Data.Sqlite/SqliteCommand.cs) delegates local calls to synchronous execution. The [TursoCommand implementation](https://github.com/tursodatabase/turso/blob/607bff9fd0e547a25a97b3bf06e83bcc5d99d53c/bindings/dotnet/src/Turso.Data/TursoCommand.cs) likewise returns completed tasks around local execution and has an asynchronous remote path. Local provider async methods therefore do not satisfy the technical plan's actual async I/O requirement, and in-flight cancellation is ineffective in this probe. Threaded concurrency does not establish genuine asynchronous I/O.

## Decision and remaining verification

- Embedded official provider 0.8.3 on Windows x64 is viable for the measured concurrent transactional workload, with the explicit retry strategy above. It is not approved for production because real asynchronous I/O is mandatory in the current plan.
- The same provider offers an asynchronous HTTP remote transport. To qualify that option, use a confirmed Turso-engine (not libSQL-engine) remote test database and evaluate the same correctness, latency, conflict, cancellation and lost-acknowledgement requirements. No authorized remote endpoint or test credentials were available for this experiment; no cloud resources were provisioned.
- The project owner must either provide an authorized Turso-engine test endpoint or approve a change to the native async requirement so a bounded dedicated-thread embedded design can be investigated for production. Never silently replace Turso with another engine.
- Retain issue #3 as open until the deployment mode, actual async/cancellation requirement and full applicable licensing evidence are resolved.
