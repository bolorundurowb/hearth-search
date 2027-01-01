# GhostSearch compatibility audit

On 31 December 2026, we reviewed GhostSearch at commit [198e1e552e266f382c5f94045188e00aefcb4094](https://github.com/GotSunny/GhostSearch/tree/198e1e552e266f382c5f94045188e00aefcb4094) for issue #1. The static review covered the five Python modules, requirements, frontend and repository tree. No upstream source, assets or database have been copied into Hearth Search.

## Licensing decision

The public repository contains neither a `LICENSE` file nor a `COPYING` file. GitHub reports `license: null`, and the licence endpoint returns HTTP 404. Publication of the repository does not grant general permission to reuse its code or design. Unless the owner supplies explicit compatible permission, implement Hearth Search independently using the functional requirements below and our own brand/design. Do not distribute the upstream database, frontend, code, log or compiled files. The planned Hearth Search dependencies are reviewed in the technical plan. Exact package versions and transitives require verification on adoption.

## Source and dependencies

| File | Responsibility |
|---|---|
| `app.py` | FastAPI endpoints, request validation, rate limiting, result cache, crawl orchestration |
| `crawler.py` | URL normalisation, robots handling, rate limits, HTTP fetching, extraction, SQLite writes and deduplication |
| `indexer.py` | Tokenisation, stemming, PageRank and full inverted-index rebuild |
| `search.py` | Query interpretation, scoring, web/media results, snippets, suggestions and logs |
| `livesearch.py` | Live text, image and video results via DDGS |
| `static/index.html` | Browser search, tabs, filters, theme, previews, autocomplete and crawl control |

The unpinned Python requirements are FastAPI (MIT), Uvicorn (BSD-3-Clause), Requests (Apache-2.0), Beautiful Soup 4 (MIT) and DDGS (MIT). These are declared upstream project licences, not a resolved dependency graph or approval to use the original application. Python standard libraries provide SQLite, HTTP URL parsing, threading, hashing and mathematical operations. Hearth Search replaces these application dependencies with the .NET-oriented stack; a live search provider must be selected independently.

## API compatibility requirements

| Method and path | Parameters / request | Response or behaviour |
|---|---|---|
| GET `/` | None | Browser landing and results application |
| GET `/api/search` | `q` required; `type` defaults to `web`, supports `images`, `videos`; `page` 1–100; `safe` default `on`, `off` disables; `source` default `auto`, supports `local`, `live` | `query`, `type`, `page`, `per_page`, `total`, `results`, `did_you_mean`, `took_ms`, `live_count`, optional `cached` |
| GET `/api/suggest` | `q` | `suggestions` array, up to eight strings |
| POST `/api/click` | `query`, `url`, `position` | `ok` boolean; invalid query or non-HTTP(S) URL returns 422 |
| GET `/api/stats` | None | `pages_crawled`, `documents_indexed`, `vocabulary_size`, `images`, `videos`, `links`, `queries_logged`, `db_size_mb`, `last_crawl_at` |
| GET `/api/health` | None | Stats plus `ok` |
| POST `/api/crawl` | `seeds` (nonempty), `max_pages` (1–1000, default 100), `allow_external` and `refresh` (default false) | Synchronous legacy response: `crawled`, `errors`, `duplicates`, `not_modified`, `skipped_fresh`, `indexed`; 409 if another run holds lock |

Web hits include `title`, `url`, `display_url`, `favicon`, `snippet`, `score`, `source`. Image hits include `src`, `thumbnail`, `alt`, `width`, `height`, `page_url`, `source`. Video hits include `src`, `kind`, `thumbnail`, `title`, `duration`, `page_url`, `source`. Media responses use page 1 and result-count page size. Legacy auto mode combines local and live when fewer than five local results are available. Web page size is ten. Search, suggestions and click routes have a legacy limiter of twenty requests per ten seconds. Preserve useful response shapes and query operators, expose `/api/suggest` as an alias, and support legacy stats/health as appropriate. Explicitly document the durable asynchronous crawl API change and configurable query forwarding.

## Storage and migration

SQLite uses WAL with thread-specific connections. The following inventory identifies the source schema and intended destination. The upstream database itself was not accessed and may contain unrelated or sensitive historical content.

| Table | Fields | Hearth Search handling |
|---|---|---|
| `pages` | URL primary key, title, text, lang, favicon, meta_description, og_title, og_image, canonical_url, headings, lists, content_hash, simhash, etag, last_modified, last_crawled_at | Import into documents; validate canonical identity, retain metadata, parse structured heading/list values and recompute hashes when needed |
| `images` | id, page_url, src, alt, width, height | Media type image; stable identity based on document and source |
| `videos` | id, page_url, src, kind, video_id, thumbnail, title, duration | Media type video; retain provider and metadata |
| `links` | src_url, dst_url composite key | Resolve source IDs and preserve destination URLs |
| `domains` | domain, favicon, crawl_delay | Host metadata where useful |
| `query_log` | query, ts | Optional privacy-scoped import |
| `click_log` | query, url, position, ts | Optional privacy-scoped import |
| `documents` | doc_id, url, title, norm, pagerank, lang, last_crawled_at | Derived; rebuild from authoritative documents |
| `postings` | term, doc_id, tf_title, tf_head, tf_body | Derived; rebuild Lucene index |
| `terms_df` | term, df, display | Derived; rebuild search vocabulary |

The crawler has an in-memory frontier, so there is no durable legacy crawl job to migrate. Legacy page timestamps, content and links must be migrated only from an authorised database snapshot. Inspect actual schema versions and counts before import. The code includes a destructive upgrade for old page schemas; use read-only source inspection, never run its migrations against an original database.

## Ranking, extraction and behaviour

The upstream search tokenises words, removes stopwords and applies Porter stemming. Its inverted index stores field term counts; title gets three times and headings twice the body weight. Queries use weighted synonym expansion, logarithmic term frequency and inverse document frequency, normalised by document length, then multiply by authority and freshness. Authority uses normalised PageRank from the link graph. Exact phrases are checked against body text, exclusions against normalised tokens, and site/file extension conditions restrict candidates. Suggestions draw on history, headings and vocabulary; spelling uses bounded edit distance. Snippets emphasise dense term matches and lists when the query calls for procedural answers. Media ranking uses page-level relevance and media metadata. SafeSearch is a text-based blocklist.

The crawler accepts HTTP(S) URLs, strips fragments and common tracking parameters, uses robots policies, conditional fetches, depth limits, per-domain and global rate limits, content hashes and near-duplicate detection. It extracts text, metadata, headings, lists, images, videos and outbound links. The frontend offers web/image/video results, theme persistence, keyboard shortcuts, pagination, suggestions, image previews and crawl controls. Implement these generic functions independently with Hearth branding and accessibility. Harden destination validation, administrative access, snippet handling, query privacy and crash recovery as specified in the technical plan.

## Verification and decisions

- Reviewed static source at the pinned revision and cross-checked table declarations, function signatures, endpoint decorators, response fields, ranking expressions and dependencies. The published source was consulted for interoperability facts only.
- Upstream licence API and file inventory verify the absence of a declared licence; reuse is disallowed pending explicit permission. Independent implementation is the default.
- No runtime parity or legacy benchmark is claimed. Issue #2 removed the legacy baseline requirement.
- The migration plan and API implementation issues retain responsibility for validating actual user-owned snapshots and executable contract tests once Hearth Search exists.
