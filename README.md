<p align="center">
  <img src="assets/branding/hearth-search-logo.png" alt="Hearth Search" width="340">
</p>

# Hearth Search

A self-hosted web search and discovery engine designed for fast, continuous crawling, indexing and retrieval on infrastructure you control.

## Project status

Hearth Search is in early development. The architecture and visual identity are drafted, and the .NET 10 modular solution is scaffolded. The database schema, transactional document storage, fixture import, Lucene.NET index foundation and [local query pipeline](docs/features/local-search.md) are implemented. Crawling, continuous indexing, search endpoints and release images are forthcoming.

## Planned capabilities

- Continuous, domain-aware crawling with durable jobs and restart recovery.
- Local web, image and video search with advanced query operators.
- BM25 relevance scoring, authority, freshness, snippets and autocomplete.
- Optional live web search with local, live and blended result modes.
- A responsive, accessible browser interface with light and dark themes.
- Self-hosted deployment using Docker and persistent storage.

## Architecture

The application targets .NET 10 and ASP.NET Core. Embedded Turso is the selected authoritative data store, using verified concurrent MVCC writes and dedicated bounded database workers. Lucene.NET provides a rebuildable local search index. AngleSharp is planned for page and media extraction.

See the [architecture](docs/architecture.md) for module boundaries and design decisions, and the [technical implementation plan](TECHNICAL_PLAN.md) for data design, security, performance targets and delivery phases. Browse the [documentation index](docs/README.md) for feature details.

## Development

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and PowerShell 7. From the repository root:

```sh
dotnet restore HearthSearch.slnx --locked-mode
pwsh -NoProfile -File scripts/check-dependency-licenses.ps1
dotnet build HearthSearch.slnx --configuration Release --no-restore
dotnet test --solution HearthSearch.slnx --configuration Release --no-build --no-restore
```

The solution has six application projects under `src/` and separate unit, integration and benchmark projects under `tests/`. The tests enforce the project-reference boundaries and exercise the HTTP health endpoints using a real local server.

To run the API scaffold:

```sh
dotnet run --project src/HearthSearch.Api -- --urls http://localhost:8080
```

The process exposes `GET /health/live` and `GET /health/ready`. The database schema is initialized before the host starts serving requests. Readiness currently has no ongoing dependency checks; these will be added as the indexing and persistence services mature. Logs are written to the console as JSON lines with their scopes included.

### Configuration

Settings are bound to typed options in `HearthSearch.Core.Configuration` and validated when the application starts, so an invalid value stops startup instead of failing later. Each configuration section can be set with an environment variable such as `Indexing__Path=/data/index`, or with a command-line argument such as `--Search:PageSize=25`. Keep secrets in environment variables or a secret store rather than in committed files.

| Section | Setting | Starting value |
|---|---|---:|
| `Database` | `Path` | `data/hearth.db` |
| | `BatchSize` | 100 |
| | `MaximumBatchBytes` | 1048576 |
| | `FlushInterval` | 250 ms |
| | ReadWorkers | 2 |
| | WriteWorkers | 4 |
| | QueueCapacity | 16 |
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

The benchmark project exercises bounded transactional document writes and persistent Lucene indexing (pass --index to select the latter). See [transactional persistence](docs/features/transactional-persistence.md) for the workload and measured results.

```sh
dotnet run --project tests/HearthSearch.Benchmarks --configuration Release
```

### Dependency reviews

The application scaffold uses the .NET and ASP.NET Core shared frameworks (MIT). Its NuGet dependencies are `Microsoft.Extensions.Options` (MIT, used by the typed options in Core) and the OpenTelemetry packages (Apache-2.0, used by the API). Embedded Turso 0.8.3 (MIT) supplies authoritative persistence. Lucene.NET 4.8.0-beta00018 and J2N 2.1.0 (Apache-2.0) support the derived index. The remaining locked NuGet dependencies are development-only test tooling. [Reviewed package versions and licenses](dependency-licenses.json) are checked in CI after a locked restore. The review includes direct and transitive packages, and validates package content hashes against the lock files. A package whose exact version has not been reviewed, whose hash has changed, or whose license is outside the permitted set (MIT, Apache-2.0, BSD-2-Clause or BSD-3-Clause) fails the check and must be resolved before merging.

When changing dependencies, review the exact package's NuGet license metadata, license files, bundled native libraries and third-party notices before updating the review record. Preserve the required license texts and notices if distributing third-party material. Test tooling is restored separately and is excluded from application releases.

## Roadmap and contributions

Development is tracked in [GitHub issues](https://github.com/bolorundurowb/hearth-search/issues) and [milestones](https://github.com/bolorundurowb/hearth-search/milestones). The initial milestone covers source assessment and database feasibility.

See the [contribution guide](CONTRIBUTING.md) for branch, worktree and pull request conventions, and [repository instructions](AGENTS.md) for implementation and verification requirements.

## License

Hearth Search is licensed under the [GNU Affero General Public License v3.0](LICENSE) (`AGPL-3.0-only`). Third-party components remain subject to their respective licenses.
