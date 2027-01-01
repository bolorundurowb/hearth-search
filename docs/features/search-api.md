# Search API and external engines

The API serves the [Angular client](web-frontend.md) and JSON on the same origin. Run the [build steps](../../README.md#development) before starting the API. Local search and suggestions read Lucene directly. A search never waits for a crawl, database read or external service in Local mode.

## Requests

| Route | Behaviour |
| --- | --- |
| GET /api/settings | Enabled engines, gateway host, query length limit, source link and feature flags. No credentials. |
| GET /api/search?q=bread | Web search. Optional `type=web\|images\|videos`, `page=1` to 100 for web, `safeSearch=true`, `language` and `mode=local\|live\|blended`. Media uses page 1. Invalid input returns 400. |
| GET /api/autocomplete?q=br | Local suggestions as a JSON array. Accepts `safeSearch`. No personalised history is collected. |
| GET /api/suggest?q=br | The same suggestions as `{"suggestions": []}` for earlier GhostSearch clients. |
| GET /api/index/status | Public index generation, checkpoint, pending changes, failures and rebuild progress. |
| POST /api/click | Disabled (404) unless `Browser__ClickMetrics=true`. Accepts `{"rank":1}` for ranks 1–1000. The metric counts top-three and other clicks without URLs or query text. |
| GET /health/live and /health/ready | [Host checks](solution-scaffold.md). |

Search responses use camel-case [search records](../../src/HearthSearch.Core/Search/SearchContracts.cs). Use `hasMore` for navigation. Local totals reflect the bounded candidate set. Live and blended totals count returned items on the current page. External estimates can be absent, so the last page may lead to an empty page. Titles and URLs are plain text. Only encoded snippets with highlight marks belong in an HTML binding. Angular sanitises this binding.

The browser uses hash routes. Search text can appear in browser history, API request URLs and proxy logs. Avoid recording query strings. Local mode sends no queries to a gateway. Media previews are opt-in because the browser contacts external sites to load them.

## Differences from GhostSearch

The [compatibility audit](../phase-0/ghostsearch-audit.md) records the earlier contract. Query operators, result types, page limits and page sizes are the same. Clients that were written for GhostSearch need the following changes.

| GhostSearch | Hearth Search |
| --- | --- |
| Snake-case fields such as `display_url`, `per_page` and `did_you_mean` | Camel-case fields such as `displayUrl`, `perPage` and `didYouMean` |
| `safe=off` | `safeSearch=false` |
| `source=auto`, `local` or `live` | `mode=local`, `live` or `blended`. Local is the default, and nothing is sent to an external engine without the `X-Hearth-Forward` header. |
| `live_count` | The `source` field of each result |
| `POST /api/click` with the query and URL | `POST /api/click` with the rank only, when enabled |
| `GET /api/stats` and `/api/health` | `GET /api/index/status` and `/health/ready`. Counts of stored pages and logged queries are not published. |
| `POST /api/crawl` with `seeds` waits for the crawl to finish | `POST /api/crawl` with one `seed` returns 202 with a durable job. Poll `GET /api/crawl/{id}`. Administrative authorisation is required. |
| Twenty requests in ten seconds | No built-in limit. Apply one in the reverse proxy. |

## Administration

Set `Browser__AdminToken` from a secret store to a high-entropy token of at least 32 characters. Use HTTPS and restrict access to trusted operators. Without this setting all administrative requests fail with 401. Enter the token in the administration view or send `Authorization: Bearer <token>`. The form holds it in memory only.

- POST `/api/crawl` with `{"seed":"https://example.org/","maximumPages":100,"maximumDepth":3}`. The API validates the destination and limits (1–100,000 pages and 0–20 levels), restricts the job to the seed host and returns 202 with the job and its location. Fetch-time destination and robots checks still apply.
- GET `/api/crawl/{id}` returns the definition, numeric job state and counters. POST `/api/crawl/{id}/cancel` invalidates leases. See [continuous crawling](crawling-frontier-fetching-extraction.md).
- POST `/api/index` with `{"action":"refresh"}` to request reader refresh or `{"action":"rebuild"}` to queue a durable rebuild. Both return 202. A pending rebuild returns 409. Poll index status for progress. Refresh does not wait for all pending changes to be indexed.

## Choosing a live provider

The [GhostSearch audit](../phase-0/ghostsearch-audit.md) identified Python DDGS with automatic engine selection. Hearth uses a separately operated [SearXNG JSON API](https://docs.searxng.org/dev/search_api.html). This keeps engine-specific code and credentials out of the search process and allows a single request to select one named engine. Hearth does not bundle SearXNG or use GhostSearch code.

No provider is enabled by default. We could not verify a direct DuckDuckGo agreement covering web, image and video redistribution. [Google Custom Search JSON API](https://developers.google.com/custom-search/v1/overview) closed to new customers. An engine's presence in [SearXNG's catalogue](https://docs.searxng.org/user/configured_engines.html) does not grant permission to query, combine or display its results. Enable only engines for which your deployment has permission, including attribution, display, SafeSearch and quota requirements. Do not use this adapter where terms require a different display or prohibit blending.

Use a trusted private HTTPS gateway with JSON enabled, access to `/config`, explicit engine selection enabled and defaults restricted to authorised engines. Check its logging policy. The following illustrates configuration for an operator with the necessary permissions. Replace the example origin and verify each identifier on that gateway. Omit unsupported media identifiers.

```json
{
  "Browser": {
    "Gateway": "https://search.example.org",
    "AllowForwarding": true,
    "LiveConcurrency": 4,
    "TimeoutMs": 1500,
    "Engines": [
      { "Name": "DuckDuckGo", "Web": "duckduckgo", "Images": "duckduckgo images", "Videos": "duckduckgo videos" },
      { "Name": "Google", "Web": "google", "Images": "google images", "Videos": "google videos" },
      { "Name": "Bing", "Web": "bing", "Images": "bing images", "Videos": "bing videos" }
    ]
  }
}
```

Select Live or Blended and an engine before submitting. The API requires the exact approved name in `X-Hearth-Forward` (for example `DuckDuckGo`). Missing consent or an unsupported selection returns 403. External mode is never inferred from low local recall. Keep an internet-facing deployment behind an authenticated, rate-limited proxy. The header indicates a selection and does not authenticate users.

The provider checks enabled identifiers against the gateway catalogue, cached for one minute. Keep gateway configuration stable during this interval. It sends only the explicit engine identifier, query, page, language and SafeSearch setting via POST. Category expansion and query overrides can select other engines, so the adapter omits the category parameter and falls back on queries containing `!`, `&`, `<` or `>`. The gateway controls upstream SafeSearch support. No redirects or cookies are accepted.

The adapter shares connections, limits responses to 2 MiB and 100 usable hits, and rejects excess work without waiting for a slot. Three consecutive failures open the selected engine's circuit for 30 seconds. Timeout, saturation, invalid data, unavailable engines and upstream failures return local results with `X-Hearth-Fallback: local`. Caller cancellation stops work. External results are never stored in the local cache.

Blended requests run local and live lookups concurrently. Within each page, normalised URLs receive one reciprocal rank contribution per source (1 divided by 60 plus one-based position). Equal ranks retain encounter order, local first. A duplicate keeps the local record. Results from different pages can overlap because upstream pagination is independent.

## Verification

Run `dotnet test --solution HearthSearch.slnx -c Release`. HttpCompatibilityTests checks operators, the exact fields of each response, suggestions, input errors and index status over HTTP. BrowserTests exercises loopback HTTP and controlled gateway responses, including disabled engines, cancellation, timeout, saturation, circuit breaking, unsafe URLs and duplicate ranking. Before activating a real gateway, verify its enabled identifiers and test each permitted category with a non-sensitive query. Check the returned source and fallback header.

On Windows x64 with .NET 10.0.16 and 20 logical processors, `dotnet run -c Release --project tests/HearthSearch.Benchmarks -- --search` used 10,000 synthetic documents and 500 sequential uncached operations per case. The table compares the original reranker on the same branch with two runs after switching to numeric doc values. All values are p95 milliseconds.

| Operation | Stored fields | Column reads | Repeat |
| --- | ---: | ---: | ---: |
| Two words | 8.400 | 3.939 | 3.165 |
| Word and site | 1.966 | 3.620 | 2.072 |
| Misspelling | 3.726 | 4.620 | 3.786 |
| Images | 7.460 | 7.381 | 7.215 |
| Autocomplete | 4.494 | 4.144 | 4.528 |

Two-word latency improved in both samples. Other cases varied and do not establish a general speed-up. A separate one-document loopback smoke test measured 0.53 ms p95 over 500 sequential cached HTTP requests after 50 warm-ups, including JSON decoding. These checks do not measure production concurrency or upstream latency.
