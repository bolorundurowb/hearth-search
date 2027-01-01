# Hearth Search documentation

- [Architecture](architecture.md) describes the module boundaries and architectural decisions.
- [Technical implementation plan](../TECHNICAL_PLAN.md) describes the target design and delivery phases.
- [Phase 0 source audit](phase-0/ghostsearch-audit.md) records compatibility and licensing findings.
- [Phase 0 Turso feasibility study](phase-0/turso-feasibility.md) records database experiments and results.

## Feature documentation

Every new feature must have a Markdown document under `docs/`, preferably `docs/features/<feature-name>.md`. Use descriptive lowercase, hyphen-separated filenames and link each new document from this index. Existing documentation may be extended where it already covers the feature.

Create or update the document in the same change as the implementation. When changing a feature, first read its existing documentation and keep that record aligned with the delivered behavior. Document the following where applicable.

- Feature purpose, scope and linked issue or requirements.
- Implemented behavior, user flows, configuration, API contracts and data model.
- Module responsibilities, architectural decisions, rationale, trade-offs and invariants.
- Operational requirements, error handling, security, recovery and compatibility considerations.
- Verification, tests and benchmark results, including how to reproduce them.
- Known limitations, outstanding work and decisions still requiring validation.

Distinguish implemented behavior from proposed work. Link related documents and code paths so future contributors can recover context without relying on prior conversations or pull request history. Update the architecture and technical plan alongside feature documentation when architectural decisions materially change.

## Features

- [Solution scaffold and liveness](features/solution-scaffold.md)
- [Database schema and migrations](features/database-schema.md)
- [Transactional persistence and fixture import](features/transactional-persistence.md)
- [Lucene.NET index schema and compatibility](features/lucene-index-schema.md)
- [Angular web frontend (planned)](features/web-frontend.md)
- [Frontend interface design prompt](frontend-design-prompt.md)
- [Local search](features/local-search.md)
- [Authority and freshness reranking](features/authority-and-freshness-reranking.md)
