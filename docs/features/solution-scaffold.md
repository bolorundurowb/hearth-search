# Solution scaffold and liveness

The .NET 10 solution provides six application modules with project-reference boundaries and separate unit, integration and benchmark projects. The API is the composition root. See the [architecture](../architecture.md) for module responsibilities.

## Running the scaffold

From the repository root, run:

```sh
dotnet run --project src/HearthSearch.Api -- --urls http://localhost:8080
```

The endpoint `GET /health/live` reports process liveness. Dependency readiness is planned alongside persistence and indexing.

## Verification

CI restores locked NuGet dependencies, audits licenses, builds Release and runs the unit and integration tests. `ModuleDependencyTests.cs` enforces project references. `HealthEndpointTests.cs` exercises the liveness endpoint using an HTTP server. The benchmark project is an executable scaffold for future workloads.
