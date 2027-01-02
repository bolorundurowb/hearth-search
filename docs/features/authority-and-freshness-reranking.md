# Authority and freshness reranking

Implements [issue 19](https://github.com/bolorundurowb/hearth-search/issues/19). Combines periodic PageRank authority computation with two-stage top-K reranking using normalized BM25 text relevance, PageRank authority and document freshness.

## PageRank computation and generation publication

- `AuthorityStorage` (`HearthSearch.Infrastructure`) reads a consistent link-graph snapshot from `documents` and `links` on a dedicated database worker. Outgoing links resolve `destination_document_id` or fall back to matching `destination_url` against `documents.canonical_url`. Self-links and duplicate edges are ignored.
- `PageRankCalculator` (`HearthSearch.Indexing`) runs bounded power iteration over a compressed sparse row (CSR) outgoing adjacency representation, redistributing dangling-node rank evenly across all nodes. Iteration stops when L1 change falls below `PageRankConvergenceTolerance` or `PageRankMaxIterations` is reached. Scores are normalized to `[0, 1]` relative to the highest-authority node.
- `AuthorityStorage.PublishGenerationAsync` writes the new generation into `search_authority` in a single concurrent transaction and deletes the generations it replaces. For documents whose score changed by at least `PageRankMinimumScoreDelta` from the previous generation, it increments `documents.version` and appends an `upsert` event to `index_changes`.
- `IndexOutbox` joins each outbox document with its score from the latest `search_authority` generation (defaulting to `0.0` before any generation is published), so `IndexWorker` updates the Lucene `authority` field incrementally.
- `PageRankWorker` (`HearthSearch.Api`) runs periodically on `Indexing:PageRankInterval`.

## Two-stage reranking

For web searches, `SearchService` retrieves up to `Search:CandidateCount` candidates using BM25, then passes them to `CandidateReranker`:

1. **Text relevance:** BM25 scores are normalized across the candidate set to `[0, 1]` by dividing by the maximum BM25 score in the candidate set.
2. **Authority:** The stored Lucene `authority` value, clamped to `[0, 1]`.
3. **Freshness:** Exponential decay \(\exp(-\ln(2) \cdot \text{ageDays} / \text{FreshnessHalfLifeDays})\) computed from `updated_at` relative to the current UTC time (`0.0` if `updated_at <= 0`).

The combined score is the weighted average of the three normalized signals. Ties are broken deterministically by document ID ascending. Reranking uses the identifier from the existing sort key and reads authority and update time from segment-local numeric doc values. Each request keeps its own column readers. Only the final page loads stored fields for display and snippets. No schema change or rebuild is required.

## Configuration

| Section | Setting | Default | Purpose |
| --- | --- | ---: | --- |
| `Indexing` | `PageRankInterval` | 1 hour | Interval between background PageRank runs |
| `Indexing` | `PageRankDampingFactor` | 0.85 | PageRank damping factor in `(0, 1)` |
| `Indexing` | `PageRankMaxIterations` | 50 | Maximum power iterations per run |
| `Indexing` | `PageRankConvergenceTolerance` | 1e-6 | L1 convergence threshold |
| `Indexing` | `PageRankMinimumScoreDelta` | 1e-4 | Minimum authority change required to queue reindexing |
| `Search` | `TextWeight` | 0.70 | Weight for normalized BM25 text score |
| `Search` | `AuthorityWeight` | 0.20 | Weight for normalized authority score |
| `Search` | `FreshnessWeight` | 0.10 | Weight for normalized freshness score |
| `Search` | `FreshnessHalfLifeDays` | 30.0 | Half-life in days for freshness decay |

## Verification

- `PageRankCalculatorTests` covers empty/single-node graphs, hub/spoke authority ordering, dangling nodes, self-link/out-of-range filtering, determinism, and parameter validation.
- `AuthorityAndFreshnessTests` covers link-graph reading, atomic generation publication, delta-based outbox reindexing, `IndexOutbox` authority loading, and `SearchService` reranking by authority and freshness.
- `ConfigurationOptionsTests` covers validation of the new `IndexingOptions` and `SearchOptions` settings.
- Existing `SearchServiceTests` relevance judgements (NDCG@10 >= 0.95) continue to pass with the default weights.

See [Search quality and relevance evaluation](search-quality.md) for experimental host-aware weighting and measured initial results.

## Query intent and update dates

[Issue 80](https://github.com/bolorundurowb/hearth-search/issues/80) enables local intent ranking by default. Set `Search:IntentRankingEnabled` to `false` and restart to restore fixed weights. The reranker checks positive, unquoted words once per web query. Matching uses the parser's invariant lower case and exact English words. Repeated signals count once. Filters, exclusions and quoted phrases contribute no signals.

| Intent | Words | Adjustment | Default authority / freshness |
| --- | --- | --- | --- |
| Time-sensitive | latest, today, breaking, recent, news | Move half of authority to freshness | 0.10 / 0.20 |
| Navigational | login, homepage, official, portal | Move three quarters of freshness to authority | 0.275 / 0.025 |
| Evergreen | definition, history, tutorial, guide, reference | Move half of freshness to authority | 0.25 / 0.05 |
| Uncertain | No match or multiple groups | Keep configured weights | 0.20 / 0.10 |

The text weight and decay half-life stay fixed. A zero authority or freshness weight disables transfers. These heuristics can miss implicit intent or misread names. The normalised query already determines the signals. Cached scores remain fixed until expiry, eviction or a generation change.

For crawled pages, `updated_at` records first observation or the last observed change to the title or content hash. A 304, an identical fetch or a metadata-only change advances `fetched_at` without renewing freshness. Metadata can still trigger reindexing. HTTP validators do not establish publication dates. Imported documents use their supplied update time. Missing and non-positive dates earn zero freshness. Future dates have zero age. Existing timestamps are retained without a backfill.

`SearchServiceTests` checks the three profiles, conflicting and absent signals, exclusions, missing dates, cache reuse and ordering. `CrawlFrontierTests` checks validator-only and content changes. See the [fixed-weight comparison](search-quality.md#intent-ranking-comparison).
