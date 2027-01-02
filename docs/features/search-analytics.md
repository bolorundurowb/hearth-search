# Search analytics

Operators can see how much an instance is used, how quickly it answers and how often a search finds nothing. Collection is off by default. When it is on, Hearth Search keeps daily totals only.

## Turn on collection

Set `Browser__SearchAnalytics=true` and restart the service. Add `Browser__ClickMetrics=true` to include click totals. Open **Administration → Analytics** and choose a period.

| Setting | Default | Purpose |
| --- | ---: | --- |
| `Browser__SearchAnalytics` | false | Saves daily search totals |
| `Browser__AnalyticsRetentionDays` | 30 | UTC days to keep, including today (1–365) |
| `Browser__ClickMetrics` | false | Accepts clicks from the results page. Click totals need this and `SearchAnalytics`. |

The search preferences page tells visitors when totals or clicks are collected.

## What the view shows

| Measure | Meaning |
| --- | --- |
| Searches | Successful first-page searches of every type and mode. Opening a later page belongs to the same search. |
| Zero-result rate | Share of those searches that returned nothing |
| Average latency | Mean server time for a search, including cached answers and any wait for an external engine |
| Half and 95% of searches | Upper limit of the latency band that contains the median and the 95th percentile. The bands end at 10, 25, 50, 100, 250, 500, 1,000, 2,500 and 10,000 ms. |
| Clicks | Clicks on the top three results, and on all others |

Invalid, refused, failed and cancelled searches are not counted. Refreshing a results page counts as another search. Suggestions are not counted. Totals do not separate people from scripts, and a client can repeat searches or clicks, so treat them as indications.

The view has separate messages for collection that is off, a period without searches and click totals that are off. Totals saved before collection was turned off stay visible until they expire or are deleted. The view loads when opened, when the period changes and when you select **Refresh analytics**.

## Privacy

Only a UTC day, a fixed measure name and a number are stored. The recording code accepts a duration, whether the search was empty and whether a click was in the top three. Queries, result addresses, network addresses, browser details, account or session identifiers and times of day are not passed to it.

On an instance with one or two users, a daily total can still show that somebody searched on that day. Leave collection off if that matters. Proxy logs and OpenTelemetry exports are separate. See [request privacy](search-api.md#requests).

## Retention and deletion

Totals older than `AnalyticsRetentionDays` are removed when the service starts and when the UTC day changes. This continues after collection is turned off. A shorter retention period applies at the next start.

**Delete all totals** removes saved and unsaved totals after confirmation. It cannot be undone, and collection continues if it is on. Database backups keep their own copies, so manage their retention separately.

## API

Both endpoints need the administrator bearer token. Responses are not cached.

| Method and path | Purpose |
| --- | --- |
| GET `/api/analytics?days=7` | Totals for the last 1–365 UTC days, limited to the retention period. Other values return 400. |
| DELETE `/api/analytics` | Delete all totals. Returns 204. |

The response contains `enabled`, `clickMetrics`, `retentionDays`, `total` and `days`. Each entry has `day` (null for the total), `searches`, `zeroResults`, `averageMs`, `medianUpToMs`, `slowestUpToMs`, `topClicks` and `otherClicks`. `days` lists only days with activity, newest first. A null band limit means that the value is above 10,000 ms, or that there were no searches.

## Storage and overhead

Requests add to counters in memory and never wait for the database. A dedicated bounded database worker saves the counters once a minute, when an operator opens the view and at shutdown. A failed save keeps the counters for the next attempt. A crash can lose up to a minute of totals.

[Migration 9](database-schema.md) creates `search_analytics`. Each day uses at most 15 rows, so the longest retention period needs at most 5,475 rows. Back up the database before upgrading, because older builds reject the new migration history. No index rebuild is needed. The older `query_events` table remains unused.

Measured on 2 January 2027 on a Windows 11 computer with 20 logical processors:

| Measure | Result |
| --- | ---: |
| Recording from one thread | 76 ns per search |
| Recording from 20 threads at once | 73 ns per search overall |
| Saving the totals of one minute | 19.3 ms median, 22.5 ms at the 95th percentile |

Repeat the measurement with `dotnet run --project tests/HearthSearch.Benchmarks --configuration Release -- --analytics`.

## Verification

Integration tests cover daily totals, latency bands, restart, retention, deletion, failed saves, concurrent recording without allocation, the row limit, authorisation and validation. They also check that a query does not appear in the database files. Browser tests cover keyboard use, period selection, confirmation, the disabled, empty and unavailable states, and accessibility checks in light and dark themes at 1,280 and 360 pixels.
