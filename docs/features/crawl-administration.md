# Crawl administration

Operators use the administration page to make an empty instance searchable, check its health and manage recurring crawls. It covers [issue 56](https://github.com/bolorundurowb/hearth-search/issues/56), [issue 57](https://github.com/bolorundurowb/hearth-search/issues/57), [issue 58](https://github.com/bolorundurowb/hearth-search/issues/58) and [issue 59](https://github.com/bolorundurowb/hearth-search/issues/59).

## First crawl

1. Set `Browser__AdminToken` to a random secret of at least 32 characters and restart the service. Use HTTPS. See the [operations guide](../operations.md).
2. Open **Preferences → Settings → Administration** and [connect](../design/administration/connect.png) with the token. The page keeps it in memory only.
3. Select **Set up first crawl** on the [overview](../design/administration/setup.png). The button is available when the instance is ready.
4. [Enter the site](../design/administration/add-site.png), a small page limit and any paths to exclude. Use **Preview match** to test a URL against the scope.
5. Follow the [job](../design/administration/progress.png) until it reports **First page searchable**.

You can skip setup and resume it later. If a job already exists, resuming opens it. Adding a URL that belongs to a running or paused job also opens that job, and the page explains that the new settings were not applied.

## Instance health

The [overview](../design/administration/overview.png) shows readiness, searchable pages, pending index changes, active jobs and the ten most recent failures. It refreshes every five seconds while the browser tab is visible.

- If a refresh fails, the last values stay on screen with their time and a [stale data warning](../design/administration/stale.png).
- If the first connection fails, the page says that the [service is unavailable](../design/administration/unavailable.png).
- A value that was never recorded appears as **Unknown**. Zero means that the value is known to be zero.

## Jobs and failures

**Crawl jobs** [lists ten jobs per page](../design/administration/jobs.png), newest first. Filter by exact host or by state. Open a job for its counters, schedule and [failure details](../design/administration/failed-visit.png).

Pause, resume and cancel ask for confirmation. If the job changed in the meantime, the page says so and loads the current state. Finished jobs remain in the list after a restart.

Successful pages return to the queue for their next visit, so a recurring job stays in the running state.

## Site schedules

[Edit a schedule](../design/administration/edit.png) while its job is running or paused. The seed, page limit and depth are fixed when the job is created.

| Setting | Behaviour |
| --- | --- |
| Repeat interval | 1 to 8,760 hours. A new interval applies after each page's next visit. |
| Next visit | Moves queued pages to this time, except pages waiting to retry. Leave it blank to keep the current times. |
| Scope | The seed host, with or without its subdomains. |
| Excluded paths | Up to 32 case-sensitive path prefixes. The seed must stay in scope. |

Saving a schedule applies the exclusions to queued pages and to visits in progress. The result of an excluded visit in progress is discarded. Removing an exclusion returns its pages to the queue. Excluded pages still count towards the page limit. Pages that are already indexed remain searchable.

When a page in a recurring job uses all its attempts, it is tried again after the repeat interval. In a job without an interval it is marked as failed. Robots rules, destination checks and host limits apply to every visit.

## API

All endpoints need the administration token. Responses are not cached.

| Method and path | Purpose |
| --- | --- |
| GET `/api/crawl?site=&state=&page=1` | Instance health, recent failures and one page of jobs |
| POST `/api/crawl` | Create a job. Returns 202, or 200 with the existing job when a scheduled seed is already active |
| GET `/api/crawl/{id}/progress` | Job, visits, next due time, recent failures and whether its first page is searchable |
| POST `/api/crawl/preview` | Test `sample` against the proposed scope. It does not fetch the URL |
| PUT `/api/crawl/{id}/schedule` | Change the interval, scope, exclusions and next visit |
| POST `/api/crawl/{id}/pause`, `/resume`, `/cancel` | Change the job state. Returns 409 if the state does not allow it |

```json
{
  "seed": "https://example.org/",
  "maximumPages": 100,
  "maximumDepth": 3,
  "intervalHours": 24,
  "includeSubdomains": false,
  "exclusions": ["/private/"],
  "nextVisit": "2027-01-02T08:00:00Z"
}
```

Only `seed` is required. Without `intervalHours`, the job uses `Crawling:RefreshInterval`.

## Stored data

[Migration 5](database-schema.md) adds job activity and failure records. Back up the database before upgrading, because older builds reject the new migration history. No index rebuild is needed.

Each job keeps its 20 most recent failures. A record holds the job, host, reason and time. It leaves out the full URL and the error text, which can contain private data. Job details still show the seed URL to authorised operators.

## Verification

CrawlFrontierTests covers schedule edits, exclusions, restarts, duplicate seeds, repeated lease expiry, filtered history and cancellation. DatabaseSchemaTests covers the upgrade. The [browser tests](../../web/tests/browser.test.mjs) follow a first crawl from connection to a searchable page. They also cover rejected tokens, failed visits, simultaneous cancellation, and stale and unavailable states. Contrast, labels and sideways scrolling are checked in both themes at 360 and 1280 pixels.

## Known limitations

- Skipping setup lasts until you leave the page or disconnect.
- The interface cannot change the seed, page limit or depth of an existing job. Cancel it and add the site again.
- Jobs created before migration 5 show unknown visits and start times.
- Exclusions match path prefixes only. They do not support wildcards or query strings.
- No screen-reader review has been carried out.
