# Repository instructions

## Architecture

- Follow [technical plan](docs/technical-plan.md), [docs/architecture.md](docs/architecture.md) and the corresponding GitHub issue. Update architecture and feature documentation for material architectural decisions.
- Hearth Search is a self-hosted search engine that should build a private crawled index of the public web from seed URLs. A single instance cannot copy the entire internet. Keep crawl budgets, robots rules, destination checks and host limits in any open-web crawl work.
- Target .NET 10. Use the planned modular solution with Core independent of infrastructure and API as the composition root.
- Use embedded Turso 0.8.3 as authoritative persistence and Lucene.NET as a rebuildable search index. Run synchronous Turso operations on dedicated bounded database workers, exposing asynchronous queue admission and completion to callers. Use explicit concurrent write transactions and fresh connections for conflict retries.
- Keep crawling, indexing and query execution independently bounded. Use asynchronous I/O where supported, cancellation tokens, typed options, dependency injection and structured logging. Cancel queued database work and check cancellation between bounded native operations.
- Preserve transactional document and index-change writes, version-aware replay and restart-safe crawl leases.

## Implementation and verification

- Prefer small, focused changes and established project conventions. Avoid unrelated refactoring.
- Add tests for new behaviours and regressions, particularly concurrency, persistence, recovery, query contracts and crawl policies.
- Once the solution exists, restore, build and run relevant tests before marking an issue complete. Record benchmark results for performance-sensitive changes.
- Keep secrets and runtime data outside version control. Validate crawler destinations, redirects, robots policies and configured limits. Sanitise extracted content and snippets.
- Preserve accessibility and responsive light/dark theme behaviour. Use the supplied brand assets and tokens.
- Verify third-party licensing and retain required notices before incorporating external material.

## Repository workflow

- Follow [contribution guide](docs/CONTRIBUTING.md) for branch, worktree, commit and pull request conventions.
- Name issue branches `<issue-number>/<description>` and issue worktrees `.worktrees/issue-<issue-number>`. Use lowercase hyphen-separated descriptions. For work without an issue, use the description alone for the branch and `.worktrees/<description>` for the worktree.
- Use concise imperative pull request titles describing the outcome. Use the [pull request template](.github/pull_request_template.md) to record motivation, issue links, changes, verification results and documentation or operational impact.
- Link work to its issue when practical. Keep acceptance criteria and documentation current.
- Keep authorship and attribution metadata accurate and limited to authorised references. Review branch names, commit messages, trailers, pull requests, documentation and comments before publication.
- Never mention AI assistants, their vendors or their tools in branch names, worktree names, commit messages, trailers, pull requests, issues, code comments or documentation. Do not add AI co-author trailers or "generated with" lines, even when a tool adds them by default.

## Documentation

- Write documentation in Nigerian English (en-NG). Preserve technical identifiers, commands, official names and quoted text.
- Document every feature under [docs/](docs/README.md), creating a file under `docs/features/` or updating the existing feature document in the same change as the implementation.
- Read relevant feature documentation before modifying a feature. Keep its description, decisions, contracts, configuration, operational implications, verification and known limitations accurate.
- Link feature documents from the documentation index. Update architecture and the technical plan for material architectural changes. Capture durable context in the repository rather than relying on issue or pull request conversations alone.

## Licensing and dependencies

- License original Hearth Search code under AGPL-3.0-only. Preserve third-party copyright and licence notices.
- Before adding or upgrading a dependency, verify the exact version and applicable licences of direct and transitive packages, native libraries, bundled frontend assets, and redistributed container components.
- Prefer compatible permissive licences such as MIT, Apache-2.0, BSD-2-Clause and BSD-3-Clause. Review copyleft, dual-licensed and custom terms in the actual integration and distribution context. Resolve unknown or incompatible licences before merging.
- Keep the dependency licence audit in CI. Maintain required third-party notices and ship the applicable licence texts and corresponding source or source offers with releases.
- Provide a prominent corresponding-source link in the web application in accordance with AGPL-3.0 section 13. Ensure release source links identify the deployed version.
- Do not copy GhostSearch material until its reuse permissions are established.
