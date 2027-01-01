<p align="center">
  <img src="assets/branding/hearth-search-logo.png" alt="Hearth Search" width="340">
</p>

# Hearth Search

Hearth Search crawls websites, indexes their content and answers queries on infrastructure you control. You can keep searching while the index updates or rebuilds.

## What works today

- The [crawler](docs/features/crawling-frontier-fetching-extraction.md) schedules visits, observes host limits and resumes interrupted work. AngleSharp extracts text, links and media.
- [Embedded Turso](docs/features/transactional-persistence.md) stores documents and pending index changes together. The [Lucene.NET worker](docs/features/lucene-index-schema.md) applies those changes and can rebuild a lost index.
- The [local search service](docs/features/local-search.md) supports web, image and video queries, BM25 ranking, snippets, spelling suggestions, autocomplete and SafeSearch. Applications can call `ISearchService` directly.

The [Angular interface](docs/features/web-frontend.md) uses the [search and administration API](docs/features/search-api.md). Search stays local unless an administrator configures an authorised SearXNG gateway and the user selects an external engine. See the [technical plan](docs/technical-plan.md) for the delivery phases.

Download the [approved search prototype](docs/design/hearth-search.html) and open it in a browser to try the homepage and results offline. It uses sample data. See the [design decisions](docs/features/web-frontend.md#approved-design) for the Angular implementation.

## Development

Build the client first with Node.js 26.13.0 and npm. The API serves the generated assets directly.

```sh
cd web
npm ci --ignore-scripts
npm run build
cd ..
```

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and PowerShell 7. Run these checks from the repository root.

```sh
dotnet restore HearthSearch.slnx --locked-mode
pwsh -NoProfile -File scripts/check-dependency-licenses.ps1
dotnet build HearthSearch.slnx --configuration Release --no-restore
dotnet test --solution HearthSearch.slnx --configuration Release --no-build --no-restore
```

The solution has six application projects under `src/` and separate unit, integration and benchmark projects under `tests/`. The tests enforce the project-reference boundaries and exercise the HTTP health endpoints using a real local server.

Start the API locally.

```sh
dotnet run --project src/HearthSearch.Api -- --urls http://localhost:8080
```

The host applies database migrations before it accepts requests. Check [health and readiness](docs/features/solution-scaffold.md) at `GET /health/live` and `GET /health/ready`. Use `GET /api/index/status` to follow indexing and rebuilds. The console logs each event as a line of JSON and includes its scope.

### Configuration

The application checks `HearthSearch.Core.Configuration` options at start-up. Invalid settings prevent it from starting. Use environment variables such as `Indexing__Path=/data/index` or command-line arguments such as `--Search:PageSize=25` to override defaults. Keep secrets in environment variables or a secret store.

| Section | Setting | Starting value |
|---|---|---:|
| `Database` | `Path` | `data/hearth.db` |
| | `BatchSize` | 100 |
| | `MaximumBatchBytes` | 1048576 |
| | `FlushInterval` | 250 ms |
| | `ReadWorkers` | 2 |
| | `WriteWorkers` | 4 |
| | `QueueCapacity` | 16 |
| `Indexing` | `Path` | `data/index` |
| | `RefreshInterval` | 1 second |
| | `CommitInterval` | 5 seconds |
| `Crawling` | `GlobalFetchConcurrency` | 16 |
| | `PerHostConcurrency` | 2 |
| | `ParseWorkers` | min(4, logical CPU count) |
| | `BoundedStageCapacity` | 256 |
| | `RefreshInterval` | 30 days |
| `Search` | `CandidateCount` | 200 |
| | `PageSize` | 10 |
| | `MediaResultLimit` | 60 |
| | `MaximumQueryLength` | 256 |
| | `MaximumConcurrentQueries` | logical CPU count |
| | `CacheCapacity` | 1000 |
| | `CacheDuration` | 5 minutes |
| | `AdditionalSafeSearchTerms` | empty |
| | `SafeSearchBlockedHosts` | empty |
| `Telemetry` | `ServiceName` | `hearth-search` |
| | `OtlpEndpoint` | unset (recorded but not exported) |
| | `SampleRatio` | 1.0 |

OpenTelemetry traces and metrics cover ASP.NET Core, outgoing HTTP calls made through `IHttpClientFactory`, and the shared `HearthSearch` activity source and meter defined in Core. Telemetry is exported over OTLP only when `Telemetry__OtlpEndpoint` is set to an `http` or `https` endpoint. Log levels follow the standard `Logging` configuration section, for example `Logging__LogLevel__Default=Debug`.

The benchmark project measures transactional document writes by default. Append `-- --index` for Lucene indexing or `-- --search` for local queries. See [transactional persistence](docs/features/transactional-persistence.md) for the write workload and measured results.

```sh
dotnet run --project tests/HearthSearch.Benchmarks --configuration Release
```

### Dependency reviews

CI checks the [reviewed packages and licences](scripts/dependency-licenses.json) after a locked restore. It compares each direct and transitive dependency with the approved version and content hash. Resolve any mismatch or unapproved licence before merging. The audit accepts MIT, Apache-2.0, BSD-2-Clause and BSD-3-Clause.

When changing dependencies, review the exact package's NuGet licence metadata, licence files, bundled native libraries and third-party notices before updating the review record. Preserve the required licence texts and notices if distributing third-party material. Test tooling is restored separately and is excluded from application releases.

## Roadmap and contributions

Development is tracked in [GitHub issues](https://github.com/bolorundurowb/hearth-search/issues) and [milestones](https://github.com/bolorundurowb/hearth-search/milestones).

Start with the [documentation index](docs/README.md) and [architecture](docs/architecture.md). See the [contribution guide](docs/CONTRIBUTING.md) for branch, worktree and pull request conventions, and [repository instructions](AGENTS.md) for implementation and verification requirements.

## Licence

Hearth Search is licensed under the [GNU Affero General Public License v3.0](LICENSE) (`AGPL-3.0-only`). Third-party components remain subject to their respective licences.
