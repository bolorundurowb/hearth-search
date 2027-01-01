# Turso .NET feasibility findings

The tests for issue #3 confirmed that embedded Turso 0.8.3 supports concurrent access. They also showed that the provider could neither run embedded operations asynchronously nor reliably interrupt an operation in progress. The project owner accepted the trade-off of running synchronous calls on a bounded pool of dedicated workers.

## Reproduction

From the repository root, run:

```powershell
dotnet restore experiments/TursoFeasibility --locked-mode
dotnet run --project experiments/TursoFeasibility -c Release --no-restore
```

The original experiment uses the official managed provider and a disposable local database. It performs parameter binding, rollback, committed replay, a cancellation/async probe and a mixed workload with independent readers and writers. No external endpoint or secrets are used. The workload is synthetic and measures database operations, not end-to-end crawler or search throughput. A failed assertion exits nonzero. A failed run can leave its uniquely named temporary database for investigation.

## Package and platform inventory

All three resolved NuGet packages are version 0.8.3 and declare MIT, as verified from their restored Nuspecs and the committed lock file:

| Package | Relationship | Licence |
|---|---|---|
| Turso.Data.Sqlite.Provider | Direct | MIT |
| Turso.Data.Common | Transitive | MIT |
| Turso.Data.Native | Transitive | MIT |

The native package lists `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64` and mobile runtime assets. Only Windows x64 was executed here. Linux container support is still pending actual platform tests.

Package manifests identify exact upstream revision [607bff9fd0e547a25a97b3bf06e83bcc5d99d53c](https://github.com/tursodatabase/turso/tree/607bff9fd0e547a25a97b3bf06e83bcc5d99d53c). Its [MIT licence](https://github.com/tursodatabase/turso/blob/607bff9fd0e547a25a97b3bf06e83bcc5d99d53c/LICENSE.md) and [third-party notices](https://github.com/tursodatabase/turso/blob/607bff9fd0e547a25a97b3bf06e83bcc5d99d53c/NOTICE.md) include MIT and Apache-2.0 terms compatible with AGPL-3.0. Preserve applicable licence and copyright notices. The NuGet graph contains no other package dependencies; a complete audit of native Rust-linked dependencies and actual redistributed container contents remains required before release.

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

The pinned [SqliteCommand implementation](https://github.com/tursodatabase/turso/blob/607bff9fd0e547a25a97b3bf06e83bcc5d99d53c/bindings/dotnet/src/Turso.Data.Sqlite/SqliteCommand.cs) delegates local calls to synchronous execution. The [TursoCommand implementation](https://github.com/tursodatabase/turso/blob/607bff9fd0e547a25a97b3bf06e83bcc5d99d53c/bindings/dotnet/src/Turso.Data/TursoCommand.cs) likewise returns completed tasks around local execution and has an asynchronous remote path. Local provider async methods therefore failed the original proof-of-concept async I/O requirement, and in-flight cancellation is ineffective in this probe. Threaded concurrency does not establish genuine asynchronous I/O.

## Approved decision and follow-up verification

- Embedded Turso 0.8.3 is selected as the authoritative store, based on the verified concurrent workload. The project owner approved proceeding despite the synchronous native execution path on 31 December 2026.
- Phase 1 implements dedicated bounded read and write workers and caller-facing asynchronous queue admission/completion. Respect the cancellation boundary between bounded operations and retries. Use explicit `BEGIN CONCURRENT` and fresh non-pooled connections for failed-transaction retries.
- The remote transport is outside the selected deployment architecture. Linux amd64 and arm64 runtime smoke tests, complete native-linked dependency auditing and actual failure-injection testing remain implementation and release acceptance requirements.
- Issue #3 is complete as a feasibility investigation and decision. Its test results retain the actual native async and in-flight cancellation limitations.
