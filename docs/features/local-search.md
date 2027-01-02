# Local search

Use `ISearchService` for web, image and video searches or autocomplete. Each request reads only the local Lucene index, so it needs neither a Turso query nor a call to an external provider.

The implementation covers issues [18](https://github.com/bolorundurowb/hearth-search/issues/18), [20](https://github.com/bolorundurowb/hearth-search/issues/20), [21](https://github.com/bolorundurowb/hearth-search/issues/21), [22](https://github.com/bolorundurowb/hearth-search/issues/22), [77](https://github.com/bolorundurowb/hearth-search/issues/77), [78](https://github.com/bolorundurowb/hearth-search/issues/78) and [87](https://github.com/bolorundurowb/hearth-search/issues/87).

The [public HTTP endpoints](search-api.md) default to this local pipeline.

## Structure

- Core defines the request and response records, `ISearchService` and the index field names.
- Search implements the query pipeline. It reads the index through its own `ISearcherSource` interface, so it still depends only on Core.
- API connects that interface to `LuceneIndex` with `LuceneSearcherSource`.

A request uses one snapshot, even if the index changes while the query runs. The thread pool runs synchronous Lucene queries up to the configured concurrency limit. Cancellation takes effect in the queue or between steps. A Lucene call already in progress runs to completion.

[Advanced filters](search-api.md#advanced-filters) use the existing exact language, host and numeric update fields before selecting ranking candidates. Media inherits its parent document’s filters. No index schema change is required.

## Query language

| Syntax | Meaning |
| --- | --- |
| `word` | Matches the title, headings or body |
| `"exact phrase"` | The words must appear together and in order |
| `-word`, `-"phrase"` | Excludes matching pages |
| `site:example.org` | Restricts results to the host and its subdomains |
| `filetype:pdf` | Restricts results to URLs with that extension |
| `-site:`, `-filetype:` | Excludes a host or extension |

Several `site:` filters match any of the listed hosts, and `filetype:` works the same way. Input is never passed to Lucene's own query parser, so its special characters have no effect. An operator with an unusable value, such as `site:example.org/path`, is treated as ordinary text.

All words are required in a query of one or two words. Longer queries need 60% of their words, rounded up, because the index keeps common words and a full question rarely matches completely. Phrases are always required. A query that contains only exclusions returns nothing.

## Ranking and pagination

Scores use BM25 for initial candidate retrieval, followed by two-stage reranking with normalized text relevance, PageRank authority and freshness (see [authority and freshness reranking](authority-and-freshness-reranking.md)). Title matches have a weight of 3, headings 2 and body 1. The best field decides most of the score, and the other fields contribute a tenth of theirs. Filters do not affect scores.

Equal scores are ordered by document ID, so the order does not depend on index segments. At most `CandidateCount` results can be reached. `Total` is limited to that number, and `TotalIsCapped` reports whether more documents matched. Pages are consistent within one index generation. A refresh between two page requests can move results.

## Snippets, spelling and autocomplete

Snippets show the passage that covers the most query words. They are HTML-encoded, and `<mark>` is the only markup. Only the first 50,000 characters of a body are examined. Titles, alternative text and suggestions are plain text that clients must encode.

Spelling corrections apply only to words that do not occur in the index. Words of three or four characters allow one edit, and longer words allow two. The first letter must be correct. Operators and exclusions are kept in `DidYouMean`.

Autocomplete returns up to eight suggestions: recent queries first, then titles and headings, then likely next words, then completions of the last word. Titles leave up to three places for next words when there are any. History is held in memory for 1,000 scopes with 50 queries each. It is recorded only for successful queries that supply a `PrivacyScope`, is never shared between scopes, and is lost on restart.

### Weighted suggestion index

Completions of the last word come from an in-memory weighted finite-state transducer. It is built with the FST classes in the existing Lucene.NET package, so it adds no dependency. Each word is weighted by its document frequency, summed over title, headings and body. A lookup returns the most frequent completions without visiting every match, and equal weights are in ordinal order.

- **Typing mistakes:** the last word may contain one missing, extra, wrong or swapped letter. It must have 4 to 32 characters, and its first letter must be correct. Corrections follow the exact completions. Crawled text contains typing mistakes too, so a correction appears only if it is at least ten times as frequent as the best exact completion.
- **Refreshing:** a suggestion request starts a background build when the published index has changed. Requests never wait for it and use the previous suggestion index meanwhile. Only one build runs at a time, followed by a rest of 20 times its duration, which limits the cost during a crawl to about 5% of one core. An idle instance does not build.
- **First build:** until it finishes, completions come from a scan of the first 500 matches per field in alphabetical order, without tolerance for typing mistakes.
- **Deleted pages:** every completion is checked against the current index snapshot, so words found only on deleted pages disappear at the next refresh.
- **SafeSearch:** blocked completions are replaced by the next most frequent permitted ones, up to 1,024 candidates.
- **Privacy:** the index contains only words from crawled pages. Query history is never added to it.

The trace activity `search.suggestions.build` records the duration, word count and size of each build, or the error if it fails. After a failure the previous suggestion index stays in use.

### Next-word suggestions

After a complete word and a space, autocomplete suggests words that often follow it on indexed pages. While a word is being typed, words that fit the context come before general completions.

- **Counts:** a background build counts the pages that contain each sequence of two or three words. Repetition within a page counts once, punctuation ends a sequence, and a sequence must occur on at least two pages.
- **Ranking:** words that follow the last two typed words come first. Words that follow only the last one fill the remaining places. Each group is ordered by page count, weighted by recency. An unseen context gives no next word.
- **Recency:** a page that changed today counts as one page. Its weight approaches 0.02 as it ages, and about half is lost in every `SuggestionHalfLifeDays`. The age comes from `updated_at`, the time when the crawler last stored changed content, which also drives [freshness](authority-and-freshness-reranking.md). The minimum weight keeps an index that has not changed for months in its page-count order. A page without a time has the minimum weight. Set `SuggestionHalfLifeDays` to zero to count every page equally.
- **Operators:** `site:`, `filetype:`, exclusions and closed quotations end the context. An open quotation continues it.
- **SafeSearch and deleted pages:** each suggested phrase must occur on at least one live page in the current snapshot. With SafeSearch on, that page must also be one that SafeSearch allows.
- **Limits:** a build reads up to `SuggestionPageLimit` live pages and the first 20,000 characters of each text field. It counts at most 2,000,000 sequences at once, discarding the rarest, and keeps 500,000. Crawled pages have random identifiers, so the pages read are an even sample of the index.
- **Refreshing:** builds follow the same schedule as the weighted suggestion index, including the rest of 20 times the build duration. Each batch of 200 pages uses its own snapshot, so a build does not hold up index replacement.
- **Privacy:** only indexed text is counted. Queries never change the counts. The browser can [reorder suggestions](web-frontend.md#personalised-suggestions) by its own recent searches without sending them.

The trace activity `search.phrases.build` records the duration and the number of retained sequences. Set `SuggestionPageLimit` to zero to turn off next-word suggestions.

## Images and videos

The index stores media with its page. A media search finds matching pages, then filters and scores the individual items. An item whose own title or alternative text matches ranks above other items on the same page. Duplicate URLs and URLs that are not HTTP or HTTPS are removed.

`filetype:` refers to the media file, while `site:` refers to the page. Media responses always contain a single page, which preserves the behaviour recorded in the [compatibility audit](../phase-0/ghostsearch-audit.md).

Thumbnail, duration and favicon values are optional additions to the stored index data. The schema version is unchanged because the searchable fields are the same.

## SafeSearch

SafeSearch is on by default for searches that do not specify a setting. Operators set that default with `Search:DefaultSafeSearch`; the browser may override it for searches from that browser through a stored preference. It applies to web, image and video results, spelling corrections and suggestions. It excludes pages whose title, headings, body or media text contain a blocked word or phrase, and pages on blocked hosts. Media URLs are also checked. One match hides the whole page.

The list is applied when querying, so a configuration change needs a restart but no index rebuild. This is a small English word list, not a content classifier. It will miss some explicit material and hide some harmless pages that mention a blocked word.

## Caching

Responses are cached in memory by normalised query, result type, page, SafeSearch setting, language, domain, date range, privacy scope and source. The cache holds only the newest index generation and is emptied when a newer one is seen. Entries also expire after `CacheDuration`, and the least recently used entry is removed when the cache is full.

While crawling publishes changes every second, cached responses are short-lived. That is the cost of never serving results from an outdated index.

## Configuration

| Setting in `Search` | Default | Purpose |
| --- | ---: | --- |
| `CandidateCount` | 200 | Reachable web results, and pages examined for media |
| `PageSize` | 10 | Web results per page |
| `MediaResultLimit` | 60 | Images or videos returned |
| `MaximumQueryLength` | 256 | Characters |
| `MaximumConcurrentQueries` | Logical CPU count | Concurrent searches and suggestion lookups |
| `SuggestionVocabularyLimit` | 250000 | Most frequent words kept in memory for autocomplete |
| `SuggestionPageLimit` | 20000 | Pages read to learn which words follow each other; 0 disables next-word suggestions |
| `SuggestionHalfLifeDays` | 30 | Days after which a page counts about half as much towards next-word suggestions; 0 counts every page equally |
| `CacheCapacity` | 1000 | Cached responses; 0 disables caching |
| `CacheDuration` | 5 minutes | Maximum age of a cached response |
| `DefaultSafeSearch` | true | SafeSearch for searches that do not specify a setting |
| `AdditionalSafeSearchTerms` | Empty | Added to the built-in list; up to 500 |
| `SafeSearchBlockedHosts` | Empty | Includes subdomains; up to 500 |

## Verification

Unit tests cover query parsing and option validation. Integration tests run against a real Lucene index and cover operators, stable pagination, snippet encoding, spelling, suggestion privacy, media results, SafeSearch, cache invalidation and searching during index updates. A small judged set of pages requires full recall and an NDCG@10 of at least 0.95 for each query. It protects against regressions and does not represent relevance on real content. The suggestion index is compared with an exhaustive ranking for exact and misspelt prefixes, and tested with more than 500 matches, SafeSearch rejections, deleted pages and separate privacy scopes.

Run the benchmark from the repository root after a Release build:

```sh
dotnet run --project tests/HearthSearch.Benchmarks -c Release --no-build --no-restore -- --search
```

Results on Windows x64, .NET 10.0.16 and 20 logical processors, with 10,000 synthetic documents of about 300 words. Each row is 500 sequential requests with caching disabled.

| Request | p50 | p95 | p99 |
| --- | ---: | ---: | ---: |
| Two words | 1.949 ms | 4.156 ms | 6.825 ms |
| Word and site | 1.456 ms | 3.051 ms | 11.494 ms |
| Misspelled word | 2.766 ms | 6.075 ms | 11.173 ms |
| Images | 5.577 ms | 8.722 ms | 11.050 ms |
| Autocomplete | 0.751 ms | 4.747 ms | 6.129 ms |

On 1 January 2027 the combined domain, language and UTC date benchmark measured 1.069 ms p50, 8.277 ms p95 and 9.608 ms p99 on Windows x64 with .NET 10.0.16 and 20 logical processors. This additional row uses 500 uncached requests on 10,000 synthetic documents. All positive fixture timestamps fall on the selected day.

These figures do not include HTTP, crawling or concurrent load. The [mixed workload](mixed-workload.md) measures searches over HTTP during a crawl.

### Suggestion index compared with the scan

```sh
dotnet run --project tests/HearthSearch.Benchmarks -c Release --no-build --no-restore -- --suggestions
```

Results on 2 January 2027, Windows x64, .NET 10.0.16 and 20 logical processors, with 10,000 synthetic documents of about 300 words. Each row is 500 sequential lookups by both methods on the same snapshot. Coverage is the share of the eight most frequent completions that were returned. Misspelt prefixes contain one error and count as correct when the intended word is suggested.

| Distinct words | Prefix | Scan quality | Weighted quality | Scan p95 | Weighted p95 |
| ---: | --- | ---: | ---: | ---: | ---: |
| 20,000 | 1 letter | 44.3% | 100.0% | 3.686 ms | 1.158 ms |
| 20,000 | 2 letters | 100.0% | 100.0% | 1.406 ms | 1.104 ms |
| 20,000 | 3 letters | 100.0% | 100.0% | 1.177 ms | 1.172 ms |
| 20,000 | 4 letters | 100.0% | 100.0% | 1.134 ms | 1.044 ms |
| 20,000 | 4 letters, misspelt | 0.6% | 64.0% | 1.055 ms | 1.104 ms |
| 20,000 | 6 letters, misspelt | 0.0% | 99.2% | 1.044 ms | 1.121 ms |
| 199,758 | 1 letter | 12.7% | 100.0% | 3.427 ms | 2.744 ms |
| 199,758 | 2 letters | 25.5% | 100.0% | 3.442 ms | 1.758 ms |
| 199,758 | 3 letters | 100.0% | 100.0% | 1.912 ms | 1.671 ms |
| 199,758 | 4 letters | 100.0% | 100.0% | 2.025 ms | 2.033 ms |
| 199,758 | 4 letters, misspelt | 0.0% | 41.6% | 2.270 ms | 1.734 ms |
| 199,758 | 6 letters, misspelt | 0.0% | 94.0% | 1.868 ms | 1.956 ms |

| Distinct words | Median build | Retained memory | Allocated during build |
| ---: | ---: | ---: | ---: |
| 20,000 | 121.2 ms | 231 KiB | 13.0 MiB |
| 199,758 | 364.5 ms | 1,769 KiB | 114.4 MiB |

The scan needs no build and retains no memory. The transducer was adopted because it recovers popular words that the scan misses, at similar or lower latency. The synthetic words are built from syllables, so the quality figures do not predict results on real text.

### Next-word accuracy and cost

```sh
dotnet run --project tests/HearthSearch.Benchmarks -c Release --no-build --no-restore -- --next-words
```

Accuracy on 2 January 2027 uses the project documentation, split into 149 training and 38 held-out sections. Each method predicts 2,797 held-out words from the words before them. The figures change when the documentation changes.

| Method | Any suggestion | Correct first | Correct in top three | Correct in top eight |
| --- | ---: | ---: | ---: | ---: |
| Most frequent words, ignoring context | 100.0% | 6.6% | 12.7% | 17.4% |
| One word of context | 72.4% | 9.8% | 14.4% | 17.6% |
| Two words with fallback | 72.4% | 10.9% | 15.3% | 18.1% |

This is a small technical corpus, so the gain is modest and does not predict accuracy on crawled pages. Context mainly improves the first suggestion.

Cost was measured on Windows x64, .NET 10.0.16 and 20 logical processors, with 10,000 synthetic documents of about 300 words and 500 queries per row. The median build took 1,495 ms, allocated 262 MiB and retained 1,376 KiB for 32,579 sequences.

| Input | Next words off, p50 / p95 | Next words on, p50 / p95 |
| --- | ---: | ---: |
| Two words and a space | 0.983 / 1.745 ms | 1.104 / 2.566 ms |
| Two words and a partial word | 0.758 / 1.467 ms | 1.050 / 1.571 ms |

### Recency and personalisation

```sh
dotnet run --project tests/HearthSearch.Benchmarks -c Release --no-build --no-restore -- --recency people.json
node web/tests/suggestion-ranking.mjs people.json
```

Results on 2 January 2027, Windows x64, .NET 10.0.16, Node.js 26.13.0 and 20 logical processors. The quality test uses five random corpora of 10,000 synthetic pages dated evenly over three years. Each typed word has 12 steady continuations. In three of the four groups, an extra word takes half of the mentions for a limited time. Each figure is the share of current mentions covered by the first three suggestions, relative to the best possible three.

| Page weighting | Evergreen | Trending for 21 days | Faded 300 days ago | Ten-day burst, ended 30 days ago | Mean |
| --- | ---: | ---: | ---: | ---: | ---: |
| Static | 99.7% | 39.7% | 81.8% | 99.6% | 80.2% |
| 14-day half-life, minimum 0.02 | 96.8% | 91.1% | 89.6% | 96.9% | 93.6% |
| 30-day half-life, no minimum | 94.1% | 93.6% | 95.0% | 92.7% | 93.8% |
| **30-day half-life, minimum 0.02** | 97.3% | 81.3% | 96.8% | 97.3% | 93.2% |
| 30-day half-life, minimum 0.25 | 99.5% | 39.7% | 81.8% | 99.5% | 80.1% |
| 90-day half-life, minimum 0.02 | 98.7% | 46.1% | 98.1% | 98.8% | 85.4% |

Recency moves trending words into the first three but rarely to first place: the first suggestion covered 32.6% for the trending group, against 32.2% with static counts. The evergreen group lost 2.4 percentage points in the first three and 1.0 in first place. The 30-day setting with a minimum was chosen because it loses less on evergreen phrases than the variants with a similar mean, and because it still ranks an index that has stopped changing.

With 10,000 synthetic documents of about 300 words, recency did not measurably change the cost.

| Measure | Static | Decayed |
| --- | ---: | ---: |
| Median phrase build | 1,420 ms | 1,395 ms |
| Two words and a space, p50 / p95 | 1.208 / 2.654 ms | 1.224 / 2.722 ms |
| Two words and a partial word, p50 / p95 | 0.787 / 1.397 ms | 0.792 / 1.385 ms |

Word completions still use static page counts. A prototype that applied recency to them had to read every posting in the index, which raised the word build from 80 to 260 ms at this size and has no fixed limit. It would also let a typing mistake on a few new pages outweigh the correct spelling on many older ones, which the [correction rule](#weighted-suggestion-index) depends on.

The second command measures on-device ordering for 2,000 simulated searches. Each person has up to 20 recent searches. Half of the next searches repeat one of their ten habits, and half are drawn from everyone’s searches. A new user has no recent searches.

| Person and next search | Order | Intended search first | In first three | Mean reciprocal rank |
| --- | --- | ---: | ---: | ---: |
| New user | Server or on-device | 44.2% | 78.3% | 0.617 |
| Returning, repeated habit | Server | 44.4% | 78.0% | 0.616 |
| Returning, repeated habit | On-device | 80.9% | 90.0% | 0.856 |
| Returning, new search | Server | 44.0% | 78.6% | 0.618 |
| Returning, new search | On-device | 43.8% | 78.8% | 0.617 |

Ordering eight suggestions took 0.003 ms p95 for new users and 0.008 ms p95 for returning users. An earlier rule that matched any shared word reduced first-place accuracy for new searches by about 11 percentage points in the same simulation, so a recent search must contain the words already typed.

All of these people and pages are simulated, because Hearth Search does not collect query logs. The figures compare methods and do not predict accuracy for real searches.

## Known limitations

- Newly crawled pages become searchable after the [index worker](lucene-index-schema.md#incremental-indexing) applies the pending changes and refreshes the reader.
- There is no stemming or synonym expansion, so "stove" does not match "stoves".
- List-style snippets for procedural questions are not available because the index does not store page lists.
- Subdomain filters examine every distinct host in the index, so their cost grows with the number of hosts.
- Words from newly indexed pages reach autocomplete only after a later request has triggered a build and the build has finished.
- Next-word counts do not consider which site a page is on, so text repeated across one site, such as navigation, can rank highly.
- Pages that were all crawled for the first time together have the same age, so recency has no effect on them until some change or new pages arrive.
- After a long pause in crawling, a few new pages can outweigh many old ones. Use a longer half-life or zero for an archive that rarely changes.
- Weights are recalculated only when the index changes and a later request triggers a build.
- Languages written without spaces between words do not get next-word suggestions.
- Word frequencies include deleted pages until Lucene merges them away. This can affect the order of completions.
- Words below the `SuggestionVocabularyLimit` cut-off are never completed once the first build has finished.
- Short misspelt prefixes have many possible corrections, so the intended word is often missing from the eight suggestions.
- SafeSearch does not check the words in web page URLs.

See [Search quality and relevance evaluation](search-quality.md) for duplicate collapse, diversity and proximity configuration.
