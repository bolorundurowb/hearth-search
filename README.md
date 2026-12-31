<p align="center">
  <img src="assets/branding/hearth-search-logo.png" alt="Hearth Search" width="340">
</p>

# Hearth Search

A self-hosted web search and discovery engine designed for fast, continuous crawling, indexing and retrieval on infrastructure you control.

## Project status

Hearth Search is in early development. The architecture and visual identity are drafted, and the .NET 10 modular solution is scaffolded. Crawling, persistence, indexing, search and release images are forthcoming.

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

The solution has six application projects under `src/` and separate unit, integration and benchmark projects under `tests/`. The tests enforce the project-reference boundaries and exercise the HTTP liveness endpoint using a real local server.

To run the API scaffold:

```sh
dotnet run --project src/HearthSearch.Api -- --urls http://localhost:8080
```

The process exposes `GET /health/live`. Dependency readiness will be implemented alongside persistence and indexing.

The benchmark project is an executable scaffold for future workloads. No performance measurements are available yet.

```sh
dotnet run --project tests/HearthSearch.Benchmarks --configuration Release
```

### Dependency reviews

The application scaffold uses the .NET and ASP.NET Core shared frameworks (MIT). The locked NuGet dependencies are currently development-only test tooling. [Reviewed package versions and licenses](dependency-licenses.json) are checked in CI after a locked restore. The review includes direct and transitive packages, and validates package content hashes against the lock files.

When changing dependencies, review the exact package's NuGet license metadata, license files, bundled native libraries and third-party notices before updating the review record. Preserve the required license texts and notices if distributing third-party material. Test tooling is restored separately and is excluded from application releases.

## Roadmap and contributions

Development is tracked in [GitHub issues](https://github.com/bolorundurowb/hearth-search/issues) and [milestones](https://github.com/bolorundurowb/hearth-search/milestones). The initial milestone covers source assessment and database feasibility.

See the [contribution guide](CONTRIBUTING.md) for branch, worktree and pull request conventions, and [repository instructions](AGENTS.md) for implementation and verification requirements.

## License

Hearth Search is licensed under the [GNU Affero General Public License v3.0](LICENSE) (`AGPL-3.0-only`). Third-party components remain subject to their respective licenses.
