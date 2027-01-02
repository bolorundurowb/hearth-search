# Contributing to Hearth Search

## Getting started

Report suspected vulnerabilities privately using the [security policy](../SECURITY.md).

1. Find or create a [GitHub issue](https://github.com/bolorundurowb/hearth-search/issues) describing the problem, scope and acceptance criteria.
2. Read the [architecture](architecture.md), [technical plan](technical-plan.md) and relevant [feature documentation](README.md).
3. Install the .NET 10 SDK, Git, PowerShell 7, Node.js 26.13.0 and npm. Clone the repository (or your fork) and start from an up-to-date master.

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

## Documentation

Write in Nigerian English (en-NG). Use day–month–year dates such as 31 December 2026. Keep commands, paths, API names, quotations and licence titles in their original form. Explain what a change does, how to verify it and what operators need to know.

## Implementation and verification

Follow [repository instructions](../AGENTS.md) for module boundaries, persistence guarantees, security, licensing and tests. Add regression tests for new behaviour and keep acceptance criteria current.

Build the web client as described in the [development instructions](../README.md#development), then run the same checks as CI from the worktree root.

```sh
dotnet restore HearthSearch.slnx --locked-mode
pwsh -NoProfile -File scripts/check-dependency-licenses.ps1
dotnet build HearthSearch.slnx --configuration Release --no-restore
dotnet test --solution HearthSearch.slnx --configuration Release --no-build --no-restore
```

Record benchmark results for performance-sensitive changes. Document new features and changes to existing behaviour in [docs/](README.md) in the same pull request. Review dependency versions and licences before adding or upgrading packages.

## Pull requests

Open pull requests targeting master. Use a concise imperative title that describes the outcome, such as "Configure typed options and telemetry". Keep titles free of branch prefixes, worktree identifiers and unrelated attribution.

Use the [pull request template](../.github/pull_request_template.md) to describe the change and its motivation, link the relevant issue, identify verification results and document any operational or architectural implications. Add `Closes #7` when merging will satisfy that issue, or `Refs #7` for partial work.

Keep pull requests focused on their stated scope. Explain any remaining limitations and checks that could not be run. Review the complete diff, commit metadata, title and description before publishing. Address review feedback and ensure required checks pass before merging.

## Licensing

Original contributions are licensed under [AGPL-3.0-only](../LICENSE). Preserve third-party notices and verify licences and redistribution obligations in accordance with [repository instructions](../AGENTS.md).

## Assertions

Use OmniAssert 2.3.0 for .NET unit and integration test assertions. Use sequence equality for ordered collections. xUnit continues to provide test discovery and execution. OmniAssert is GPL-3.0-only and has no transitive NuGet dependencies. Its reviewed use is limited to the two test projects, which are excluded from release containers and application distribution. The licence audit enforces this scope and the exact package hash. Source and licence are available at https://github.com/bolorundurowb/OmniAssert/tree/v2.3.0.
