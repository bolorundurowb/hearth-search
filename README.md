<p align="center">
  <img src="assets/branding/hearth-search-logo.png" alt="Hearth Search" width="340">
</p>

# Hearth Search

A self-hosted web search and discovery engine designed for fast, continuous crawling, indexing and retrieval on infrastructure you control.

## Project status

Hearth Search is in early development. The architecture and visual identity are drafted. The application, installation instructions and release images are forthcoming.

## Planned capabilities

- Continuous, domain-aware crawling with durable jobs and restart recovery.
- Local web, image and video search with advanced query operators.
- BM25 relevance scoring, authority, freshness, snippets and autocomplete.
- Optional live web search with local, live and blended result modes.
- A responsive, accessible browser interface with light and dark themes.
- Self-hosted deployment using Docker and persistent storage.

## Architecture

The application targets .NET 10 and ASP.NET Core. Turso is the planned authoritative data store, subject to validation of its asynchronous and concurrent-write support. Lucene.NET provides a rebuildable local search index. AngleSharp is planned for page and media extraction.

See the [technical implementation plan](TECHNICAL_PLAN.md) for module boundaries, data design, security, performance targets and delivery phases.

## Roadmap and contributions

Development is tracked in [GitHub issues](https://github.com/bolorundurowb/hearth-search/issues) and [milestones](https://github.com/bolorundurowb/hearth-search/milestones). The initial milestone covers source assessment, baseline measurements and database feasibility.

See [repository instructions](AGENTS.md) for implementation and verification conventions.

## License

Hearth Search is licensed under the [GNU Affero General Public License v3.0](LICENSE) (`AGPL-3.0-only`). Third-party components remain subject to their respective licenses.
