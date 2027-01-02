# Search API and external engines

The API serves the [Angular client](web-frontend.md) and JSON on the same origin. Run the [build steps](../../README.md#development) before starting the API. Local search and suggestions read Lucene directly. A search never waits for a crawl, database read or external service in Local mode.

## Requests

[Access control](access-control.md) applies to the search APIs below. Private instances require a session or administrator bearer token.

| Route | Behaviour |
| --- | --- |
| GET /api/settings | Enabled engines, gateway host, query length limit, instance SafeSearch default (`defaultSafeSearch`), source link and feature flags. No credentials. |
| GET /api/search?q=bread | Web search. Optional `type=web\|images\|videos`, `page=1` to 100 for web, `safeSearch` (the instance `defaultSafeSearch` applies when omitted), `language` and `mode=local\|live\|blended`. Media uses page 1. Invalid input returns 400. |
| GET /api/autocomplete?q=br | Local suggestions as a JSON array. Accepts `safeSearch`, with the same instance default when omitted. No personalised history is collected. |
| GET /api/index/status | Index generation, checkpoint, pending changes, failures and rebuild progress. |
| POST /api/click | Disabled (404) unless `Browser__ClickMetrics=true`. Accepts `{"rank":1}` for ranks 1–1000. The metric counts top-three and other clicks without URLs or query text. [Search analytics](search-analytics.md) can keep daily totals. |
| GET /health/live and /health/ready | [Host checks](solution-scaffold.md). |

Search responses use camel-case [search records](../../src/HearthSearch.Core/Search/SearchContracts.cs). Use `hasMore` for navigation. Local totals reflect the bounded candidate set. Live and blended totals count returned items on the current page. External estimates can be absent, so the last page may lead to an empty page. Titles and URLs are plain text. Only encoded snippets with highlight marks belong in an HTML binding. Angular sanitises this binding.

The browser uses hash routes. Search text can appear in browser history, API request URLs and proxy logs. Avoid recording query strings. Local mode sends no queries to a gateway. Media previews are opt-in because the browser contacts external sites to load them.

## Advanced filters

For example, `GET /api/search?q=oven&type=web&domain=example.org&language=en&from=2026-01-01&to=2026-12-31` restricts the query to a domain and its subdomains, an exact language tag and the last indexed document update. Use ASCII domain labels (Punycode for internationalised names) and ISO calendar dates. Both UTC endpoints are inclusive. Either end may be omitted. A date bound excludes missing or non-positive timestamps. The timestamp does not establish the original publication date. Invalid formats and reversed dates return 400. Live and blended modes reject domain or date parameters. An external engine may interpret the existing language parameter differently, so the visual filters always choose Local.

## Result reports

Configuring an operator or admin token enables `POST /api/reports`. The JSON object contains `url` (HTTP or HTTPS, maximum 2,048 characters without credentials, query or fragment), `category` (irrelevant, broken or unsafe) and an optional `comment` of up to 500 characters. The browser strips the query and fragment and omits credentials and search history. Paths and free text can still contain sensitive data. The API does not fetch reported pages.

The application accepts bodies up to 8 KiB and limits the instance to ten attempts per fixed minute and 200 retained reports. Success returns 204. Invalid requests return 400, oversized bodies 413 and exhausted capacity 429. A busy client can consume the shared allowance. Apply additional per-client limits at the reverse proxy on public deployments.

With operator access, use `GET /api/reports`, `POST /api/reports/{id}/resolve` and `DELETE /api/reports/{id}`. Resolution keeps a record for review. Deletion removes it immediately from the live database. Both open and resolved reports expire 30 days after submission. Cleanup runs hourly while the service runs and before each store operation, including the first review after downtime. Manage backup retention separately.

## Administration

Set `Browser__AdminToken` from a secret store to a high-entropy token of at least 32 characters. Use HTTPS and restrict access to trusted operators. Named operators can instead [sign in](access-control.md) without an administrator token. Enter the token in the administration view or send `Authorization: Bearer <token>`. The browser tab holds it in memory for up to 15 minutes after connecting so that you can return to administration. Reloading or disconnecting clears it.

- POST `/api/crawl` with `{"seed":"https://example.org/","maximumPages":100,"maximumDepth":3}`. The API validates the destination and limits (1 page to `Crawling:MaximumPageBudget`, and 0–20 levels) and returns 202 with the job and its location. By default the job stays on the seed host. Set `"allowExternal": true` to follow eligible public links onto other hosts. Omitted limits use the [default budget](crawl-administration.md#crawl-budget) for the scope. `seeds` may add more starting URLs. Fetch-time destination and robots checks still apply.
- The crawl endpoint also accepts a repeat interval, subdomain scope, excluded paths and a first visit time. See [crawl administration](crawl-administration.md#api) for these fields and for the job list, progress, preview, schedule, pause and resume endpoints.
- GET `/api/crawl/{id}` returns the definition, numeric job state and counters. POST `/api/crawl/{id}/cancel` invalidates leases. See [continuous crawling](crawling-frontier-fetching-extraction.md).
- GET `/api/configuration` returns the effective settings for the read-only Settings and System views. It omits the administrator token.
- GET and DELETE `/api/analytics` read and delete [daily search totals](search-analytics.md#api).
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

Select External search (live) or Local + external (blended) and an engine before submitting. The API requires the exact approved name in `X-Hearth-Forward` (for example `DuckDuckGo`). Missing consent or an unsupported selection returns 403. External mode is never inferred from low local recall. Keep an internet-facing deployment behind an authenticated, rate-limited proxy. The header indicates a selection and does not authenticate users.

The provider checks enabled identifiers against the gateway catalogue, cached for one minute. Keep gateway configuration stable during this interval. It sends only the explicit engine identifier, query, page, language and SafeSearch setting via POST. Category expansion and query overrides can select other engines, so the adapter omits the category parameter and falls back on queries containing `!`, `&`, `<` or `>`. The gateway controls upstream SafeSearch support. No redirects or cookies are accepted.

The adapter shares connections, limits responses to 2 MiB and 100 usable hits, and rejects excess work without waiting for a slot. Three consecutive failures open the selected engine's circuit for 30 seconds. Timeout, saturation, invalid data, unavailable engines and upstream failures return local results with `X-Hearth-Fallback: local`. Caller cancellation stops work. External results are never stored in the local cache.

Blended requests run local and live lookups concurrently. Within each page, normalised URLs receive one reciprocal rank contribution per source (1 divided by 60 plus one-based position). Equal ranks retain encounter order, local first. A duplicate keeps the local record. Results from different pages can overlap because upstream pagination is independent.

## Manage external providers

Use **Administration → Providers** (`#/admin?view=Providers`) to see the deployment’s authorised engines, categories, gateway and health. Every configured engine supports Web. Image and video support depend on the deployment identifiers. The administration token protects both endpoints. Neither returns credentials or gateway engine identifiers.

| Method and path | Behaviour |
| --- | --- |
| GET `/api/providers` | Returns forwarding permission, gateway authority and authorised engines with their enabled state, categories and health. When forwarding is off, the list is empty and the gateway is hidden. |
| PUT `/api/providers` | Send e.g. `{"name":"Example","enabled":false}`. Returns the updated list. Unknown engines and engines barred by the deployment return 403. Missing fields and unsupported properties return 400. |

**Disable** stops new external requests for that name. Requests already admitted can finish. **Enable** asks for confirmation. Only deployment configuration can grant permission or change the gateway or identifiers. New names start enabled when forwarding is authorised. Overrides follow the exact engine name across restarts, including removal and later restoration of the same name. If a save times out, select **Refresh** to check the committed value. To stop all forwarding, set `Browser__AllowForwarding=false` and restart.

Health is passive and shared across categories. **Unknown** means no observed result since start-up. **Available** records a successful response. **Unavailable** records a failed request or an identifier absent from the gateway catalogue. **Cooling down** means the circuit is open. Refresh reads these observations without sending queries. A disabled engine retains its last observation until restart. Check the gateway catalogue and service availability if failures persist.

Public `GET /api/settings` lists only enabled engines. The `web`, `images` and `videos` fields are now capability flags. After a toggle, clients must send the engine’s non-empty `revision` in `X-Hearth-Provider-Revision` alongside `X-Hearth-Forward` after obtaining fresh consent. Unchanged engines initially have an empty revision. A stale request receives 403 before forwarding. The browser clears consent, runs the search locally and refreshes capabilities. Reload other open tabs to see newly enabled engines. The revision is public and does not authenticate a client.

## Verification

For [issue 61](https://github.com/bolorundurowb/hearth-search/issues/61), `ProviderChangesPersistAndInvalidatePriorConsent` checks authorisation, restart, stale consent and local fallback. The browser suite exercises keyboard toggles, cancelled activation, consent after restoration and light and dark views at 360 and 1280 pixels. It also checks that an open tab retries locally after a revision change and requests consent again.

Run `dotnet test --solution HearthSearch.slnx -c Release`. HttpContractTests checks operators, the exact fields of each response, suggestions, input errors and index status over HTTP. BrowserTests exercises loopback HTTP and controlled gateway responses, including disabled engines, cancellation, timeout, saturation, circuit breaking, unsafe URLs and duplicate ranking. Before activating a real gateway, verify its enabled identifiers and test each permitted category with a non-sensitive query. Check the returned source and fallback header.

On Windows x64 with .NET 10.0.16 and 20 logical processors, `dotnet run -c Release --project tests/HearthSearch.Benchmarks -- --search` used 10,000 synthetic documents and 500 sequential uncached operations per case. The table compares the original reranker on the same branch with two runs after switching to numeric doc values. All values are p95 milliseconds.

| Operation | Stored fields | Column reads | Repeat |
| --- | ---: | ---: | ---: |
| Two words | 8.400 | 3.939 | 3.165 |
| Word and site | 1.966 | 3.620 | 2.072 |
| Misspelling | 3.726 | 4.620 | 3.786 |
| Images | 7.460 | 7.381 | 7.215 |
| Autocomplete | 4.494 | 4.144 | 4.528 |

Two-word latency improved in both samples. Other cases varied and do not establish a general speed-up. A separate one-document loopback smoke test measured 0.53 ms p95 over 500 sequential cached HTTP requests after 50 warm-ups, including JSON decoding. These checks do not measure production concurrency or upstream latency.
