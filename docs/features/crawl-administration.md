# Crawl administration

Operators use the administration page to make an empty instance searchable, check its health and manage recurring crawls. It covers [issue 56](https://github.com/bolorundurowb/hearth-search/issues/56), [issue 57](https://github.com/bolorundurowb/hearth-search/issues/57), [issue 58](https://github.com/bolorundurowb/hearth-search/issues/58) [issue 59](https://github.com/bolorundurowb/hearth-search/issues/59) and the public-web crawl in [issue 106](https://github.com/bolorundurowb/hearth-search/issues/106).

## First crawl

1. [Configure a named operator](access-control.md) or set `Browser__AdminToken` to a random secret of at least 32 characters and restart the service. Use HTTPS. See the [operations guide](../operations.md).
2. Sign in as an operator and open **Administration**, or [connect](../design/administration/connect.png) with the deployment token.
3. Select **Set up first crawl** on the [overview](../design/administration/setup.png). The button is available when the instance is ready.
4. [Enter the starting URL](../design/administration/add-site.png), how often to repeat the crawl and when to start. You can add more starting URLs. Open **Crawl limits and scope** to set a page limit, follow the public web or stay on the seed host, and exclude paths or hosts. Use **Preview match** to test a URL against the scope. A public-web crawl follows eligible links onto other hosts until the page limit is reached. Leave the limits blank to use the [default budget](#crawl-budget). One instance cannot copy the entire internet.
5. Follow the [job](../design/administration/progress.png) until it reports **First page searchable**.

You can skip setup and resume it later. If a job already exists, resuming opens it. Adding a URL that belongs to a running or paused job also opens that job, and the page explains that the new settings were not applied.

## Session and navigation

The token stays in the memory of the browser tab and is never written to browser storage. You can leave to search and return within 15 minutes of connecting without entering it again. Reloading the page or selecting **Disconnect** clears it at once.

Overview, Sites, Search index, Reports, Providers, Settings, System and each site have their own address, such as `#/admin?view=Sites`. The browser's Back button works between them, and a saved address opens the same section after you connect. On narrow screens the sections are behind a menu button.

Leaving the add or edit form with unsaved changes asks for confirmation.

## Instance health

The [overview](../design/administration/overview.png) shows whether the service is ready, searchable pages, pending index changes, active sites and the ten most recent failures. It refreshes every five seconds while the browser tab is visible. Refreshing pauses while you edit a site or read the configuration.

- If a refresh fails, the last values stay on screen with their time and a [stale data warning](../design/administration/stale.png).
- If the first connection fails, the page says that the [service is unavailable](../design/administration/unavailable.png).
- A value that was never recorded appears as **Unknown**. Zero means that the value is known to be zero.

## Sites and failures

**Sites** [lists ten crawl jobs per page](../design/administration/jobs.png), newest first, with the last successful and next visit. Filter by exact host or by state. Open one for its counters, schedule and [failure details](../design/administration/failed-visit.png).

Pause, resume and cancel ask for confirmation. If the job changed in the meantime, the page says so and loads the current state. Finished jobs remain in the list after a restart.

Successful pages return to the queue for their next visit, so a recurring job stays in the running state. The page shows such a job as **Scheduled** when no page is due or being fetched. **Due now** counts pages that can be visited immediately, and **Scheduled for later** counts refreshes and retries with a future time. The state filter uses the stored state, so scheduled jobs appear under running.

### Discovered hosts

Job details show how far a crawl has spread. **Discovered hosts** gives the number of hosts with accepted URLs and lists the ten with the most. Each entry shows its accepted URLs and how many are due now.

- A host is counted once the job accepts one of its URLs, even if robots rules or destination checks later refuse the visit. See **Failure details** for refused visits.
- Hosts whose URLs are all excluded are left out.
- A finished job loses a URL from this list when a later job accepts the same URL. Its final counters do not change.

The list is read from the whole queue of the job at each refresh. The [frontier benchmark](../../tests/HearthSearch.Benchmarks/FrontierBenchmark.cs) measured the progress request on a development computer with 50,000 queued URLs:

| Hosts | Median before | Median with hosts | 95th percentile with hosts |
| --- | --- | --- | --- |
| 500 | 80 ms | 119 ms | 136 ms |
| 50,000 | 97 ms | 282 ms | 307 ms |

## Instance settings

Open **Administration → Settings** (`#/admin?view=Settings`) to review the effective limits and enabled providers. For [issue 48](https://github.com/bolorundurowb/hearth-search/issues/48), **Save defaults** replaces all three values together. Site depth counts links from the seed. Zero visits only the seeds. The public web keeps unlimited depth unless a job specifies one.

A new job uses each explicit limit first, then the saved default, then the deployment values below. The deployment maximum always applies. Lowering it caps saved budgets without overwriting them. Raising it can therefore restore the previous budgets. The last successful save wins. Jobs already created keep their limits.

Use **Reset defaults** and confirm to remove the saved values immediately. After a timeout, reopen Settings to check what was saved before retrying. If the interface is unavailable, send an authenticated DELETE to the endpoint below. Credentials, provider permissions, host controls and destination checks remain under deployment control. See [operations](../operations.md#crawling).

Migration 7 stores one optional row in Turso. Back up the stopped instance before upgrading and restore that backup before reverting to an older build. No index rebuild is required.

## Crawl budget

Without saved defaults, the table below applies. Every job has a page budget that is fixed when the job is created. [Issue 101](https://github.com/bolorundurowb/hearth-search/issues/101) covers the rules for public-web crawls.

| Job | Default page limit | Default depth |
| --- | --- | --- |
| Public web | `Crawling:OpenWebPageBudget` (10,000) | No limit |
| Seed host, with or without subdomains | 100, or `Crawling:MaximumPageBudget` if that is lower | 3 |

A request may set 1 page up to `Crawling:MaximumPageBudget` (100,000 by default) and a depth of 0 to 20. Leaving the depth out of a public-web request removes the depth limit, so the page budget decides when discovery ends.

- The budget counts every URL that the job accepts, including seeds, failed pages and pages excluded later. The queue can therefore never grow past the budget, but the number of searchable pages can be lower.
- A public-web crawl accepts new URLs until the budget is used, the job is paused or cancelled, or no eligible URLs remain. Links found after the budget is used are not queued.
- After the budget is used, the job still visits its queued pages and keeps refreshing the pages that it has. It stays in the running state. Job details show the accepted URLs next to the limit.
- Each job has its own budget. Several jobs together can store more pages than the maximum for one job.
- There is no storage limit. Choose a page budget that suits the free disk space.

Changing the settings affects new jobs only. Existing jobs keep their stored limits, and their schedules can still be edited after the maximum is lowered.

## Site schedules

[Edit a schedule](../design/administration/edit.png) while its job is running or paused. The seed, page limit and depth are fixed when the job is created.

| Setting | Behaviour |
| --- | --- |
| Repeat interval | 1 to 8,760 hours. A new interval applies after each page's next visit. |
| Next visit | Moves queued pages to this time, except pages waiting to retry. Leave it blank to keep the current times. |
| Scope | Public web, the seed host, or the seed host and its subdomains. New jobs default to the public web. |
| Excluded hosts | Up to 32 hosts, including their subdomains. The seeds must remain in scope. |
| Excluded paths | Up to 32 case-sensitive path prefixes. The seed must stay in scope. |

Saving a schedule applies the exclusions to queued pages and to visits in progress. The result of an excluded visit in progress is discarded. Removing an exclusion returns its pages to the queue. Excluded pages still count towards the page limit. Pages that are already indexed remain searchable.

When a page in a recurring job uses all its attempts, it is tried again after the repeat interval. In a job without an interval it is marked as failed. Robots rules, destination checks and host limits apply to every visit.

## Index, reports and configuration

- **Search index** applies pending changes or rebuilds the index from all stored pages. Search stays available during a rebuild. The index generation and checkpoint are under **Diagnostics**. You can also [inspect and remove a stored page](lucene-index-schema.md#inspect-and-remove-a-page).
- [**Providers**](search-api.md#manage-external-providers) shows engine health and controls which authorised engines are available.
- **Analytics** shows [daily search totals](search-analytics.md) when collection is on.
- **Review reports** filters result reports by status and category and links to each reported page.
- **Settings** includes [new crawl defaults](#instance-settings). **System** shows deployment-managed database and indexing values.

## API

All endpoints require an operator session or the administration token. Responses are not cached.

| Method and path | Purpose |
| --- | --- |
| GET `/api/crawl?site=&state=&page=1` | Instance health, recent failures and one page of jobs |
| POST `/api/crawl` | Create a job. Returns 202, or 200 with the existing job when a scheduled seed is already active |
| GET `/api/crawl/{id}/progress` | Job, visits, pages due now (`due`), next due time, recent failures and whether its first page is searchable. `hostCount` is the number of discovered hosts, and `hosts` lists up to ten as `host`, `accepted` and `due` |
| GET `/api/configuration` | Effective search, crawling, provider, privacy, database and indexing settings |
| PUT `/api/configuration/defaults` | Replace all defaults with integer fields `sitePages`, `siteDepth` and `openWebPages`. Invalid input returns 400. Success returns the saved values. |
| DELETE `/api/configuration/defaults` | Remove the override and return the deployment defaults |
| POST `/api/crawl/preview` | Test `sample` against the proposed scope. It does not fetch the URL |
| PUT `/api/crawl/{id}/schedule` | Change the interval, scope, exclusions and next visit |
| POST `/api/crawl/{id}/pause`, `/resume`, `/cancel` | Change the job state. Returns 409 if the state does not allow it |

```json
{
  "seed": "https://example.org/",
  "seeds": ["https://example.org/docs", "https://other.test/"],
  "maximumPages": 100,
  "maximumDepth": 3,
  "intervalHours": 24,
  "includeSubdomains": false,
  "allowExternal": false,
  "exclusions": ["/private/"],
  "excludedHosts": ["ads.example.net"],
  "nextVisit": "2027-01-02T08:00:00Z"
}
```

Only `seed` is required. Without `maximumPages` or `maximumDepth`, the job uses the [default budget](#crawl-budget) for its scope. A `maximumDepth` of `null` in a stored job means that it has no depth limit. `seeds` may add more starting URLs, up to 32 in total. Duplicate seeds are ignored. Without `intervalHours`, the job uses `Crawling:RefreshInterval`. Set `allowExternal` to `true` to follow eligible public links onto other hosts. `excludedHosts` refuses those hosts and their subdomains, including after redirects. Existing jobs keep the scope stored when they were created. Schedule edits keep that stored external-host setting.

## Stored data

[Migration 5](database-schema.md) adds job activity and failure records. Back up the database before upgrading, because older builds reject the new migration history. No index rebuild is needed.

Each job keeps its 20 most recent failures. A record holds the job, host, reason and time. It leaves out the full URL and the error text, which can contain private data. Job details still show the seed URL to authorised operators.

## Verification

BrowserTests verifies authorisation, validation, a restart with a lower maximum and reset. Browser tests exercise keyboard submission and reset. CrawlFrontierTests covers schedule edits, due counts, exclusions, restarts, duplicate seeds, repeated lease expiry, filtered history and cancellation. It also runs the crawler from one seed across several hosts with stubbed responses. That test covers robots rules, private destinations, redirects, excluded hosts, a restart and cancellation. Another test loads a site-scoped job in its earlier stored format and checks that it stays on its host. DatabaseSchemaTests covers the schema upgrade. The [browser tests](../../web/tests/browser.test.mjs) follow a first crawl from connection to a searchable page. They also cover returning to a session, section addresses, unsaved changes, protected configuration, rejected tokens, failed visits, simultaneous cancellation, and stale and unavailable states. Contrast, labels and sideways scrolling are checked in both themes at 360 and 1280 pixels.

## Known limitations

- **Sites** shows one entry for each crawl job. A host with several jobs, including cancelled ones, appears several times.
- Skipping setup lasts until you leave the page or disconnect.
- The interface cannot change the seed, page limit or depth of an existing job. Cancel it and add the site again.
- Jobs created before migration 5 show unknown visits and start times.
- Exclusions match path prefixes only. They do not support wildcards or query strings.
- No large crawl of the live public web has been measured. [Issue 82](https://github.com/bolorundurowb/hearth-search/issues/82) tracks capacity.
- No screen-reader review has been carried out.
