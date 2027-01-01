# Container packaging and dual-registry release

This guide is for operators who deploy Hearth Search with Docker or Docker Compose and for maintainers who publish container releases. It covers the multi-stage container build, Compose deployment, platform smoke tests, dual-registry publishing, tag policy, rollback and licensing compliance.

## Container image

The root `Dockerfile` builds a single OCI image in three stages:

1. `web-build` uses `node:22-bookworm-slim` to run `npm ci --ignore-scripts` and `npm run build` in `web/`, producing the compiled Angular interface and third-party notices in `src/HearthSearch.Api/wwwroot`.
2. `dotnet-build` uses `mcr.microsoft.com/dotnet/sdk:10.0` to restore locked NuGet dependencies (`--locked-mode`) and publish `HearthSearch.Api` in `Release` configuration. It accepts `APP_VERSION` and `SOURCE_REVISION` build arguments so the compiled assembly records the exact release version and Git commit SHA for the AGPL-3.0 corresponding-source link.
3. `runtime` uses the glibc-based `mcr.microsoft.com/dotnet/aspnet:10.0` image to maintain compatibility with embedded Turso native libraries.

Runtime behaviour:

- Runs as the unprivileged `app` user (non-root) and listens on port `4327` (`ASPNETCORE_HTTP_PORTS=4327`).
- Uses an exec-form entrypoint (`ENTRYPOINT ["dotnet", "HearthSearch.Api.dll"]`) so `SIGTERM` triggers graceful shutdown, flushing durable index changes and releasing crawl leases.
- Persists the embedded Turso database under `/data/db/hearth.db` and the Lucene.NET index under `/data/index`, with `/data` declared as a volume owned by `app:app`.
- Includes `curl` for the container `HEALTHCHECK`, probing `http://127.0.0.1:4327/health/ready`.
- Includes `/app/LICENSE` and `/app/wwwroot/notices.txt`. Source files, tests, local databases and credentials are excluded via `.dockerignore`.

## Docker Compose deployment

The root `compose.yaml` starts Hearth Search with a named persistent volume (`hearth-data`) mounted at `/data`, port `4327` exposed and a 30-second `stop_grace_period`.

```sh
docker compose up -d
```

To build locally from source instead of pulling a published image:

```sh
docker compose up -d --build
```

To run a specific published version from GHCR or Docker Hub, set `HEARTH_IMAGE`:

```sh
HEARTH_IMAGE=ghcr.io/bolorundurowb/hearth-search:1.0.0 docker compose up -d
```

Run only one container instance against a given `/data` volume. The Lucene index directory is single-writer and locked while the process runs. Allocate separate volumes for independent instances.

## CI and platform smoke tests

The `container-smoke-test` job in `.github/workflows/ci.yml` runs on pull requests and pushes to `master` with read-only permissions and no registry credentials. It builds and tests native `linux/amd64` (`ubuntu-latest`) and `linux/arm64` (`ubuntu-24.04-arm`) images using `scripts/smoke-test-container.sh`.

The smoke-test script verifies:

- The container runs as a non-root user and includes `/app/LICENSE` and `/app/wwwroot/notices.txt`.
- No credential-like environment variables are baked into the image configuration.
- `/health/live`, `/health/ready`, `/`, `/notices.txt`, `/api/settings` (including the AGPL corresponding-source URL), `/api/search` and `/api/index/status` respond cleanly.
- `/data/db/hearth.db` and `/data/index` are created in the persistent volume.
- `docker stop` shuts down cleanly and a recreated container reuses the persisted volume without error.

## Dual-registry release workflow

`.github/workflows/publish-container.yml` publishes identical verified multi-platform manifests (`linux/amd64`, `linux/arm64`) to:

- GHCR: `ghcr.io/<github-owner>/hearth-search`
- Docker Hub: `docker.io/<dockerhub-namespace>/hearth-search`

The workflow is triggered by SemVer tags (`v*.*.*`) or manual `workflow_dispatch` (with an optional `dry_run` mode that builds, smoke-tests and scans without pushing). It uses repository-scoped concurrency (`publish-container`, `cancel-in-progress: false`), pinned action commit SHAs, and the protected `container-release` environment for publishing.

Release steps:

1. `validate` enforces the SemVer tag format, runs the full web build, locked .NET restore, dependency licence audit (`scripts/check-dependency-licenses.ps1`), Release build and test suite.
2. `verify-platforms` builds native `linux/amd64` and `linux/arm64` images, runs `scripts/smoke-test-container.sh` and scans each image with Trivy (`CRITICAL,HIGH`, ignoring unfixed vulnerabilities).
3. `publish` checks that the exact immutable version tag does not already exist in either registry, builds and pushes the multi-platform manifest (using QEMU emulation for `linux/arm64`) with SBOM (`sbom: true`) and build provenance (`provenance: mode=max`) to both registries, verifies identical digests and pullability with `scripts/verify-release-artifacts.sh`, updates mutable aliases (`1.2`, `1`, `latest`) for stable releases only, creates a GitHub Release for the version tag with generated notes plus the image references and digest (marked as a prerelease for prerelease versions, and skipped in dry runs), and uploads a release report artifact.

### Tag policy

| Tag | Example | Policy |
| --- | --- | --- |
| Exact SemVer | `1.2.3` | Immutable release version |
| Minor alias | `1.2` | Latest stable patch in the minor series |
| Major alias | `1` | Latest stable release in the major series |
| Stable alias | `latest` | Latest stable release only |
| Prerelease | `1.3.0-rc.1` | Exact prerelease; never moves stable aliases |
| Commit | `sha-abcdef0` | Traceability to the source revision |

### Registry credentials

- Configure the `container-release` GitHub environment with `GHCR_TOKEN` and `DOCKERHUB_TOKEN` secrets.
- GHCR uses `secrets.GHCR_TOKEN` (falling back to `secrets.GITHUB_TOKEN` if unset) on the `publish` job only. The same job uses `secrets.GITHUB_TOKEN` with `contents: write` to create the GitHub Release.
- Docker Hub uses `github.repository_owner` and `secrets.DOCKERHUB_TOKEN` scoped to push access for the `hearth-search` repository.
- Pull-request builds never receive registry credentials.

## Upgrades and rollback

- To upgrade, update `HEARTH_IMAGE` to the new immutable SemVer tag and run `docker compose up -d`. Database migrations run idempotently on start-up while preserving `/data`.
- To roll back, pin `HEARTH_IMAGE` to the prior immutable version tag and recreate the container. If a schema change is not backward-compatible, restore the pre-upgrade backup described in the [operations guide](../operations.md).
