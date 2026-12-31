# Repository instructions

## Architecture

- Follow [TECHNICAL_PLAN.md](TECHNICAL_PLAN.md) and the corresponding GitHub issue. Document material changes to architectural decisions.
- Target .NET 10. Use the planned modular solution with Core independent of infrastructure and API as the composition root.
- Use embedded Turso 0.8.3 as authoritative persistence and Lucene.NET as a rebuildable search index. Run synchronous Turso operations on dedicated bounded database workers, exposing asynchronous queue admission and completion to callers. Use explicit concurrent write transactions and fresh connections for conflict retries.
- Keep crawling, indexing and query execution independently bounded. Use asynchronous I/O where supported, cancellation tokens, typed options, dependency injection and structured logging. Cancel queued database work and check cancellation between bounded native operations.
- Preserve transactional document and index-change writes, version-aware replay and restart-safe crawl leases.

## Implementation and verification

- Prefer small, focused changes and established project conventions. Avoid unrelated refactoring.
- Add tests for new behaviors and regressions, particularly concurrency, persistence, recovery, query contracts and crawl policies.
- Once the solution exists, restore, build and run relevant tests before marking an issue complete. Record benchmark results for performance-sensitive changes.
- Keep secrets and runtime data outside version control. Validate crawler destinations, redirects, robots policies and configured limits. Sanitize extracted content and snippets.
- Preserve accessibility and responsive light/dark theme behavior. Use the supplied brand assets and tokens.
- Verify third-party licensing and retain required notices before incorporating external material.

## Repository workflow

- Use descriptive branch names, commit subjects and pull request titles that reflect the issue being addressed.
- Link work to its issue when practical. Keep acceptance criteria and documentation current.
- Keep authorship and attribution metadata accurate and limited to authorized references. Review branch names, commit messages, trailers, pull requests, documentation and comments before publication.

## Licensing and dependencies

- License original Hearth Search code under AGPL-3.0-only. Preserve third-party copyright and license notices.
- Before adding or upgrading a dependency, verify the exact version and applicable licenses of direct and transitive packages, native libraries, bundled frontend assets, and redistributed container components.
- Prefer compatible permissive licenses such as MIT, Apache-2.0, BSD-2-Clause and BSD-3-Clause. Review copyleft, dual-licensed and custom terms in the actual integration and distribution context. Resolve unknown or incompatible licenses before merging.
- Include dependency license auditing in CI once the solution is scaffolded. Maintain required third-party notices and ship the applicable license texts and corresponding source or source offers with releases.
- Provide a prominent corresponding-source link in the web application in accordance with AGPL-3.0 section 13. Ensure release source links identify the deployed version.
- Do not copy GhostSearch material until its reuse permissions are established.
