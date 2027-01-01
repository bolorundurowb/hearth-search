# Application start-up and health checks

The API brings together the [six application modules](../architecture.md#module-boundaries). It applies database migrations before accepting requests. The crawler and index worker then run in the background.

## Start the API

Run this command from the repository root after [building the solution](../../README.md#development).

```sh
dotnet run --project src/HearthSearch.Api -- --urls http://localhost:8080
```

| Endpoint | What it tells you |
| --- | --- |
| `GET /health/live` | The process can answer an HTTP request. |
| `GET /health/ready` | The host can serve requests. There are no ongoing dependency checks yet. |
| `GET /api/index/status` | The active index generation, rebuild progress, checkpoint and pending changes. |

A healthy response alone cannot tell you whether a query will include the latest crawl. Check [index status and recovery](lucene-index-schema.md#rebuild-and-loss-recovery) if results appear out of date.

## Verification

CI restores the locked packages, checks their licences, builds the Release configuration and runs the unit and integration tests. `ModuleDependencyTests.cs` checks project references. `HealthEndpointTests.cs` starts a local HTTP server and checks both health endpoints. The [benchmark project](../../tests/HearthSearch.Benchmarks) measures persistence, indexing and search separately.
