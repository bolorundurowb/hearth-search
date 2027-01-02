# Hearth Search documentation

Start with the [setup instructions](../README.md#development) to build the solution. The [architecture](architecture.md) explains how the modules fit together. The [technical plan](technical-plan.md) covers design decisions, performance targets and delivery phases.

Hearth Search builds a private crawled index of the public web from seed URLs. A single instance cannot copy the entire internet. Remaining open-web work is tracked in [issue 106](https://github.com/bolorundurowb/hearth-search/issues/106).

## Running Hearth Search

| Task | Guide |
| --- | --- |
| Deploy, configure, back up, restore and upgrade | [Operations guide](operations.md) |
| Build, run and publish container images | [Container packaging and dual-registry release](features/container-packaging-and-release.md) |
| Review measured performance and repeat the benchmark | [Mixed search and crawl workload](features/mixed-workload.md) |
| Start the API and check its health | [Application start-up and health checks](features/solution-scaffold.md) |
| Set up Turso and verify migration history | [Database schema and migrations](features/database-schema.md) |
| Save documents or import test data | [Transactional persistence and fixture import](features/transactional-persistence.md) |
| Configure private search, accounts and administrator recovery | [Sign-in and access control](features/access-control.md) |
| Set up the first crawl, follow jobs and manage crawl schedules | [Crawl administration](features/crawl-administration.md) |
| Schedule visits, enforce host limits and extract pages | [Crawling and recovery](features/crawling-frontier-fetching-extraction.md) |
| Inspect or remove pages, monitor indexing or rebuild a lost index | [Lucene.NET schema and recovery](features/lucene-index-schema.md) |
| Respond to operational alerts and review administrative changes | [Operator alerts and audit trail](features/operator-alerts.md) |
| Review search volume, latency and zero-result rates | [Search analytics](features/search-analytics.md) |
| Search from a browser, manage jobs and configure engines | [Search API and external engines](features/search-api.md) |
| Set search preferences, save results and review reports | [Search experience and privacy](features/web-frontend.md#search-preferences-and-privacy) |
| Write queries and interpret results | [Local search](features/local-search.md) |
| Compute PageRank authority and tune reranking | [Authority and freshness reranking](features/authority-and-freshness-reranking.md) |

## Design and research

- [Approved search prototype](design/hearth-search.html) (download and open offline), [Angular interface plan](features/web-frontend.md) and [design brief](frontend-design-prompt.md)
- [GhostSearch compatibility and reuse audit](phase-0/ghostsearch-audit.md)
- [Turso feasibility study and measurements](phase-0/turso-feasibility.md)

## Wiki guides

The [wiki source pages](wiki/Home.md) provide a concise entry point to the maintained guides. See [wiki publishing](wiki-publishing.md) for setup and synchronisation.

## Writing documentation

Follow the [contribution guide](CONTRIBUTING.md) and write in Nigerian English (en-NG). Add or update a guide in `docs/features/` with each feature change. Use a lower-case filename with hyphens and link it from this page.

Explain who needs the feature and how to use it. Cover its contracts, configuration, defaults, dependencies, operational risks, recovery steps and known limitations. Record how to verify the behaviour and explain any design trade-offs. Clearly identify planned work. Update the architecture and technical plan when a decision changes the design.

- [Search quality and relevance evaluation](features/search-quality.md)
