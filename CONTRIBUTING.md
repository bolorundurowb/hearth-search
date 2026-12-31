# Contributing to Hearth Search

## Getting started

1. Find or create a [GitHub issue](https://github.com/bolorundurowb/hearth-search/issues) describing the problem, scope and acceptance criteria.
2. Read the [architecture](docs/architecture.md), [technical plan](TECHNICAL_PLAN.md) and relevant [feature documentation](docs/README.md).
3. Install the .NET 10 SDK, Git and PowerShell 7. Clone the repository (or your fork) and start from an up-to-date master.

## Branches and worktrees

Use lowercase, descriptive, hyphen-separated names. For issue-backed work, use the issue number followed by a slash and the task description. For work without an issue, use a descriptive slug.

| Item | Convention | Example |
| --- | --- | --- |
| Issue branch | `<issue-number>/<description>` | `7/configure-options-telemetry-ci` |
| Branch without an issue | `<description>` | `update-contribution-guide` |
| Issue worktree directory | `.worktrees/issue-<issue-number>` | `.worktrees/issue-7` |
| Worktree without an issue | `.worktrees/<description>` | `.worktrees/update-contribution-guide` |

When an issue needs multiple independent worktrees, append a short descriptive suffix to each additional directory name. Keep worktrees local and outside tracked source files.

For example, create a worktree from the latest remote master using the issue number and task name:

```sh
git fetch origin
git worktree add .worktrees/issue-7 -b 7/configure-options-telemetry-ci origin/master
```

Keep commits focused and use descriptive imperative subjects, such as "Configure typed application options". Use accurate authorship and attribution metadata.

## Implementation and verification

Follow [repository instructions](AGENTS.md) for module boundaries, persistence guarantees, security, licensing and tests. Add regression tests for new behavior and keep acceptance criteria current.

Run the same checks as CI from the worktree root.

```sh
dotnet restore HearthSearch.slnx --locked-mode
pwsh -NoProfile -File scripts/check-dependency-licenses.ps1
dotnet build HearthSearch.slnx --configuration Release --no-restore
dotnet test --solution HearthSearch.slnx --configuration Release --no-build --no-restore
```

Record benchmark results for performance-sensitive changes. Document new features and changes to existing behavior in [docs/](docs/README.md) in the same pull request. Review dependency versions and licenses before adding or upgrading packages.

## Pull requests

Open pull requests targeting master. Use a concise imperative title that describes the outcome, such as "Configure typed options and telemetry". Keep titles free of branch prefixes, worktree identifiers and unrelated attribution.

Use the [pull request template](.github/pull_request_template.md) to describe the change and its motivation, link the relevant issue, identify verification results and document any operational or architectural implications. Add `Closes #7` when merging will satisfy that issue, or `Refs #7` for partial work.

Keep pull requests focused on their stated scope. Explain any remaining limitations and checks that could not be run. Review the complete diff, commit metadata, title and description before publishing. Address review feedback and ensure required checks pass before merging.

## Licensing

Original contributions are licensed under [AGPL-3.0-only](LICENSE). Preserve third-party notices and verify licenses and redistribution obligations in accordance with [repository instructions](AGENTS.md).
