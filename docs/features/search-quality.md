# Search quality

Issues 71–76 introduce relevance evaluation, duplicate suppression, host diversity, proximity scoring, incoming anchor retrieval and experimental host-aware authority.

## Configuration and behaviour

- Search:NearDuplicateDistance defaults to 3. Set -1 to disable duplicate suppression. The highest ranked eligible page represents its exact content hash or matching 64-bit SimHash. SimHash is used for bodies of at least 200 characters. Existing index entries without fingerprints remain searchable until rebuilt or updated.
- Search:DomainResultLimit defaults to 3. Excess results from each exact host are deferred until the other hosts have contributed, before pagination. Subdomains count separately. Explicit site and domain filters disable this adjustment. Zero disables diversity.
- Search:ProximityBoost defaults to 0.15. The optional positional phrase has slop 4 and at most eight positive unquoted terms. Set zero to disable.
- Migration 6 adds anchor text to links. Each extracted label is limited to 200 characters. The outbox reads up to 32 referring hosts with one label per host and removes identical labels. A changed source queues affected destinations in the same crawl transaction. Previously crawled pages gain anchor labels on recrawl. Existing index entries gain derived fields on rebuild or update.
- Indexing:PageRankInternalLinkWeight defaults to 1 and Indexing:PageRankDistinctReferringHosts defaults to false. The options adjust outgoing edge weights by matching hosts and the count of edges from each referring host to a destination. Production defaults retain the established PageRank calculation.

No dependencies were added.

## Relevance evaluation

Run from the repository root after a Release build.

```sh
dotnet run --project tests/HearthSearch.Benchmarks -c Release --no-build --no-restore -- --quality
```

The versioned corpus contains seven real project documentation pages and six graded queries under tests/HearthSearch.Benchmarks/corpus. It uses the project licence. The small corpus is an initial baseline, with separate tuning and held-out queries. The common timestamp and zero authority values mean it cannot establish the benefit of freshness or authority on changing web content. Compare against BM25 and review any regression in held-out NDCG or recall, or any increased zero-result rate.

Results on 2 January 2027, Windows x64, .NET 10.

| Split and query group | BM25 NDCG@10 | Reranker NDCG@10 | Quality NDCG@10 | Recall@10 (all) | Quality p95 |
| --- | ---: | ---: | ---: | ---: | ---: |
| Tuning navigation | 1.000 | 1.000 | 1.000 | 1.000 | 5.278 ms |
| Held-out navigation | 1.000 | 1.000 | 1.000 | 1.000 | 3.569 ms |
| Tuning evergreen | 0.787 | 0.787 | 0.787 | 0.500 | 2.593 ms |
| Held-out evergreen | 1.000 | 1.000 | 1.000 | 1.000 | 7.869 ms |
| Tuning time-sensitive | 1.000 | 1.000 | 1.000 | 1.000 | 2.030 ms |
| Held-out time-sensitive | 0.974 | 0.974 | 0.974 | 1.000 | 5.862 ms |

All groups returned results. The corpus index occupied 66,840 bytes and took 303.8 ms to build. The multi-host graph menu score decreased from 0.685 to 0.417 with internal weight 0.25, while the independent resource retained 1.000. Distinct referring hosts alone did not affect this graph. Timings for the tiny graph ranged from 0.012 to 2.426 ms and include startup effects.

The full solution suite passed 175 tests. The licence audit verified 48 locked package versions.

## Remaining evaluation

The initial corpus is too small to establish general web relevance or false merge rates. Larger independent multi-domain content, independently dated pages, crawl/replay stress cases, and paired latency and indexing throughput measurements are needed before treating the milestone acceptance criteria as complete. Domain diversity uses exact hosts because no public suffix data is bundled. The current benchmark is a starting point for continuing evaluation.

## Follow-up measurements

The candidate ranking path now reads fingerprints and hosts through segment-local Lucene doc values. Existing segments without host doc values use stored hosts. Rebuild the index to populate all derived fields. Compared with the initial implementation, two-word search p95 decreased from 19.480 to 6.801 ms on the 10,000-document benchmark. The earlier pre-milestone measurement was 4.156 ms.

The paired 1,000-document synthetic index measured 64,950 bytes without enrichment and 74,023 bytes with anchor text and hashes. Throughput was 7,391.6 and 8,822.4 documents/s respectively, including commit. These single-run timings include warm-up effects. On the enriched index, 200 reachable candidates collapsed to 100 unique groups, with no distinct groups lost in this fixture. The paired query p95 increased from 2.756 to 3.133 ms with quality controls enabled. Anchor-only retrieval returned 100 unique destinations. The first 200 candidates all came from one host, so this fixture cannot establish improved host coverage.

The 180-test suite includes late discovery, anchor removal, restart, acknowledged outbox scan, SimHash copies, filters and proximity eligibility tests. A repeated source crawl queues destination updates only when the label changes or is removed.

## Multi-host and convergence evaluation

A revised paired fixture interleaves four hosts in the candidate window. The dominant host supplies 70% of indexed pages. Grades give independent hosts 3 and the dominant host 2 to model preference for diverse relevant sources. With enrichment, quality controls increased NDCG@10 from 0.542 to 0.732. Both configurations reached four hosts, with the dominant host's contribution reduced by the limit. The enriched index used 74,729 bytes versus 65,436 bytes without enrichment. Paired query p95 was 2.334 ms with controls disabled and 2.372 ms enabled. The 200 reachable candidates collapsed to 100 distinct groups and anchor retrieval found 100 destinations.

The held-out corpus command now fails below 0.95 NDCG@10, below full recall or on any zero-result query. The tuning evergreen query remains an explicit exception with 0.787 NDCG and 0.5 recall. All held-out checks passed. On the authority graph, the largest score difference against a 500-iteration reference was 0.00000025. On the single-site graph, distinct host weighting increased menu score from 0.685 to 0.798, so production weighting defaults remain unchanged. All graph configurations retained judged NDCG 1.000 on the multi-site graph.

## Intent ranking comparison

On 2 January 2027 the `--quality` command compared fixed and [intent-aware weights](authority-and-freshness-reranking.md#query-intent-and-update-dates) with identical quality controls and caching disabled. Both runs produced the same relevance metrics.

| Split and group | NDCG@10 (both) | Recall@10 (both) | Fixed p95 (ms) | Adaptive p95 (ms) |
| --- | ---: | ---: | ---: | ---: |
| Tuning navigational | 1.000 | 1.000 | 5.337 | 6.384 |
| Held-out navigational | 1.000 | 1.000 | 5.945 | 3.753 |
| Tuning evergreen | 0.787 | 0.500 | 6.225 | 2.929 |
| Held-out evergreen | 1.000 | 1.000 | 8.400 | 3.252 |
| Tuning time-sensitive | 1.000 | 1.000 | 2.262 | 1.662 |
| Held-out time-sensitive | 0.974 | 1.000 | 7.082 | 3.553 |

All queries returned results. Only “latest crawl failures” triggered a profile. The other five fell back to configured weights. Equal dates and zero authority prevent this corpus from demonstrating a ranking gain. Each row covers one query with 30 timed repetitions, so run order and warm-up can affect latency.
