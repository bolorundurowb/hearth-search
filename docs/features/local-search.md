# Local search

Use `ISearchService` for web, image and video searches or autocomplete. Each request reads only the local Lucene index, so it needs neither a Turso query nor a call to an external provider.

The implementation covers issues [18](https://github.com/bolorundurowb/hearth-search/issues/18), [20](https://github.com/bolorundurowb/hearth-search/issues/20), [21](https://github.com/bolorundurowb/hearth-search/issues/21) and [22](https://github.com/bolorundurowb/hearth-search/issues/22).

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

Autocomplete returns up to eight suggestions: recent queries first, then titles and headings, then completions of the last word. History is held in memory for 1,000 scopes with 50 queries each. It is recorded only for successful queries that supply a `PrivacyScope`, is never shared between scopes, and is lost on restart.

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
| `CacheCapacity` | 1000 | Cached responses; 0 disables caching |
| `CacheDuration` | 5 minutes | Maximum age of a cached response |
| `DefaultSafeSearch` | true | SafeSearch for searches that do not specify a setting |
| `AdditionalSafeSearchTerms` | Empty | Added to the built-in list; up to 500 |
| `SafeSearchBlockedHosts` | Empty | Includes subdomains; up to 500 |

## Verification

Unit tests cover query parsing and option validation. Integration tests run against a real Lucene index and cover operators, stable pagination, snippet encoding, spelling, suggestion privacy, media results, SafeSearch, cache invalidation and searching during index updates. A small judged set of pages requires full recall and an NDCG@10 of at least 0.95 for each query. It protects against regressions and does not represent relevance on real content.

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

## Known limitations

- Newly crawled pages become searchable after the [index worker](lucene-index-schema.md#incremental-indexing) applies the pending changes and refreshes the reader.
- There is no stemming or synonym expansion, so "stove" does not match "stoves".
- List-style snippets for procedural questions are not available because the index does not store page lists.
- Subdomain filters examine every distinct host in the index, so their cost grows with the number of hosts.
- Vocabulary completion examines the first 500 matching terms per field in alphabetical order. Very short prefixes can miss common words.
- SafeSearch does not check the words in web page URLs.

See [Search quality and relevance evaluation](search-quality.md) for duplicate collapse, diversity and proximity configuration.
