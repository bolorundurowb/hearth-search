# Deployment, configuration and operations

This guide is for people who run Hearth Search. It covers deployment, every setting, secrets, backups, recovery, upgrades and known limits. The measured performance is in the [mixed workload results](features/mixed-workload.md).

## Deployment

One process serves the interface, the API, the crawler and the index worker. It needs the .NET 10 ASP.NET Core runtime and a local disk, or Docker using the root `Dockerfile` and `compose.yaml` (see [Container packaging and dual-registry release](features/container-packaging-and-release.md)).

1. Build the client with the [setup instructions](../README.md#development).
2. Publish the application with `dotnet publish src/HearthSearch.Api -c Release -o publish`.
3. Choose persistent locations outside the published folder for the database and the index.
4. Start the application from the published folder.

```sh
cd publish
Database__Path=/data/db/hearth.db Indexing__Path=/data/index \
  dotnet HearthSearch.Api.dll --urls http://127.0.0.1:4327
```

Check `GET /health/live` and `GET /health/ready`, then follow `GET /api/index/status` until `pending` approaches zero.

Run only one process for each database and index. The index directory is locked while the application runs, so a second process that uses it cannot start.

### Reverse proxy

Put a reverse proxy in front of any deployment that other people can reach. Hearth Search has no built-in user accounts, HTTPS certificate handling or request rate limit. The proxy should do the following.

- Terminate HTTPS. The administration token must never travel over plain HTTP.
- Limit the request rate for `/api/search` and `/api/autocomplete`.
- Restrict `/api/crawl` and `/api/index` to trusted operators where possible. Keep `/api/index/status` available, because the interface reads it.
- Leave query strings out of access logs, because they contain search text.

## Configuration

Set values with environment variables such as `Indexing__Path=/data/index`, command-line arguments such as `--Search:PageSize=25`, or `appsettings.json`. Array items use an index, for example `Crawling__AllowedInternalHosts__0=wiki.internal`. Durations use `hours:minutes:seconds`, and `30.00:00:00` means 30 days. Invalid values stop the application at start-up with a message that names the setting.

### Database

| Setting | Default | Purpose |
| --- | ---: | --- |
| `Path` | `data/hearth.db` | Database file |
| `ReadWorkers` | 2 | Threads for document reads |
| `WriteWorkers` | 4 | Threads for document writes |
| `QueueCapacity` | 16 | Operations that may wait in each queue before callers have to wait |
| `BatchSize` | 100 | Maximum records in one batch |
| `MaximumBatchBytes` | 1048576 | Maximum bytes in one batch |
| `FlushInterval` | 250 ms | Longest wait for a partly filled import batch |

### Indexing

| Setting | Default | Purpose |
| --- | ---: | --- |
| `Path` | `data/index` | Index directory |
| `RefreshInterval` | 1 second | How soon changes become searchable |
| `CommitInterval` | 5 seconds | How often changes are made durable |
| `MaximumUncommittedChanges` | 1000 | Number of changes that causes an earlier commit |
| `PageRankInterval` | 1 hour | Time between authority calculations |
| `PageRankDampingFactor` | 0.85 | Damping factor, between 0 and 1 |
| `PageRankMaxIterations` | 50 | Maximum iterations for each calculation |
| `PageRankConvergenceTolerance` | 0.000001 | Change at which the calculation stops |
| `PageRankMinimumScoreDelta` | 0.0001 | Smallest score change that updates a document in the index |

### Crawling

[Administration settings](features/crawl-administration.md#instance-settings) override deployment defaults for new jobs within the configured maximum. Reset them there to return to deployment values.

| Setting | Default | Purpose |
| --- | ---: | --- |
| `GlobalFetchConcurrency` | 16 | Pages in progress across all hosts |
| `PerHostConcurrency` | 2 | Pages in progress for one host |
| `PerHostMinimumDelay` | 500 ms | Shortest time between requests to one host. A longer `Crawl-delay` in robots.txt takes priority. |
| `ParseWorkers` | Up to 4 | Threads that extract text. Uses the processor count when it is below 4. |
| `BoundedStageCapacity` | 256 | Fetched pages that may wait for extraction |
| `OpenWebPageBudget` | 10000 | Page budget of a new public-web crawl that does not set its own limit |
| `MaximumPageBudget` | 100000 | Largest page limit that a new crawl may request. Must be at least `OpenWebPageBudget`. Collections above 100,000 documents have not been measured. |
| `RefreshInterval` | 30 days | Time before a page is visited again |
| `LeaseDuration` | 2 minutes | Time after which an interrupted page can be retried |
| `MaximumAttempts` | 5 | Attempts before a URL is marked as failed |
| `RetryBaseDelay` | 30 seconds | Delay before the first retry. It doubles for each later attempt. |
| `RetryMaximumDelay` | 1 hour | Longest calculated retry delay |
| `RequestTimeout` | 15 seconds | Time limit for one request |
| `MaximumResponseBytes` | 5242880 | Largest page that is read |
| `MaximumRedirects` | 5 | Redirects followed for one page |
| `RobotsCacheDuration` | 6 hours | Time that robots.txt rules are kept |
| `UserAgent` | `HearthSearchBot/1.0` with the project URL | Name sent to websites and matched against robots.txt |
| `AllowedInternalHosts` | empty | Hosts that may resolve to private addresses. Add only hosts that you intend to crawl. |

### Search

| Setting | Default | Purpose |
| --- | ---: | --- |
| `CandidateCount` | 200 | Results considered before the final ranking |
| `PageSize` | 10 | Results on each page |
| `MediaResultLimit` | 60 | Maximum images or videos returned |
| `MaximumQueryLength` | 256 | Maximum query length in characters |
| `MaximumConcurrentQueries` | Processor count | Searches that run at the same time |
| `SuggestionVocabularyLimit` | 250000 | Most frequent words kept in memory for autocomplete |
| `SuggestionPageLimit` | 20000 | Pages read to learn which words follow each other. Use 0 to turn off next-word suggestions. |
| `CacheCapacity` | 1000 | Responses kept in memory. Use 0 to turn off the cache. |
| `CacheDuration` | 5 minutes | Longest time a response is kept |
| `DefaultSafeSearch` | true | SafeSearch when a search does not specify a setting. Set to `false` to start with SafeSearch off; a visitor preference in the browser can still turn it on |
| `AdditionalSafeSearchTerms` | empty | Extra words or phrases that SafeSearch blocks |
| `SafeSearchBlockedHosts` | empty | Hosts that SafeSearch blocks, including subdomains |
| `TextWeight` | 0.70 | Importance of matching text |
| `AuthorityWeight` | 0.20 | Importance of links from other pages |
| `FreshnessWeight` | 0.10 | Importance of recent updates |
| `FreshnessHalfLifeDays` | 30 | Days after which the freshness score halves |

### Browser

[Manage authorised engines](features/search-api.md#manage-external-providers) in **Administration → Providers**. Back up the stopped instance before migration 8. Preserve the forwarding and provider revision headers at the reverse proxy.

| Setting | Default | Purpose |
| --- | ---: | --- |
| `AdminToken` | unset | Optional long-lived operator credential |
| `RequireSignIn` | false | Require authentication for search and related APIs |
| `Users` | empty | [Named operator and search-only accounts](features/access-control.md) |
| `ClickMetrics` | false | Counts clicks by position, without queries or URLs |
| `SearchAnalytics` | false | Keeps [daily search totals](features/search-analytics.md) without queries or URLs |
| `AnalyticsRetentionDays` | 30 | UTC days of search totals to keep, including today (1–365) |
| `AllowForwarding` | false | Lets users choose an external search engine |
| `Gateway` | unset | HTTPS origin of the SearXNG gateway |
| `Engines` | empty | Engines that users may choose |
| `TimeoutMs` | 1500 | Time limit for a gateway request |
| `LiveConcurrency` | 4 | Gateway requests that run at the same time |

See [choosing a live provider](features/search-api.md#choosing-a-live-provider) before you turn on forwarding.

### Telemetry and logs

| Setting | Default | Purpose |
| --- | ---: | --- |
| `ServiceName` | `hearth-search` | Name sent to the collector |
| `OtlpEndpoint` | unset | OpenTelemetry collector address. Nothing is exported when it is unset. |
| `SampleRatio` | 1.0 | Share of traces recorded, from 0 to 1 |

Logs are written to the console as one JSON object per line. Use `Logging__LogLevel__Default` to change the level.

## Secrets

Keep `Browser__AdminToken` and each `Browser__Users__N__Key` secret. See [initial setup and recovery](features/access-control.md#change-access-and-recover-administration). Generate a distinct random value of at least 32 characters, for example the output of `openssl rand -hex 32`.

- Supply it through an environment variable from a secret store. Do not put it on the command line, where other users of the machine can read it, or in a file under version control.
- To change it, update the secret and restart the application. The old token stops working immediately.

The database contains the text of every crawled page. Protect the database, its backups and the index with file permissions that suit the most private site you crawl.

## Monitoring

[Operator alerts and audit trail](features/operator-alerts.md) explains the thresholds for repeated crawl failures, pending index changes and failed rebuilds. Use **Administration → Operations** to acknowledge incidents and check recovery. Back up the stopped database before migration 10.

| Signal | What to look for |
| --- | --- |
| `GET /health/live` | The process answers requests. |
| `GET /health/ready` | The application has started. This check does not inspect the database or the index, so use the index status as well. |
| `pending` in `GET /api/index/status` | Changes that are waiting to be indexed. A value that keeps rising means that indexing is slower than crawling. |
| `failures` in `GET /api/index/status` | Should remain 0. A rising value means that a batch is being retried. The log contains the cause. |
| `database.queue.items` metric | Database operations that are waiting. A value that stays near the queue capacity means that the disk cannot keep up. |
| Free disk space | A rebuild needs room for a second copy of the index. |

## Backup

The database is the only data that must be backed up. The index can always be rebuilt from it. The supported method copies the files while the application is stopped.

1. Stop the application and wait for the process to exit. It returns unfinished pages to the queue and commits the index first.
2. Copy every file whose name starts with the database file name. For the default path, copy `hearth.db*`. The extra files can contain committed data, so a copy of `hearth.db` alone may be incomplete.
3. Start the application again.

Do not copy the files while the application is running, because the copies may not belong to the same moment.

## Restore

1. Stop the application.
2. Move the current `hearth.db*` files and the index directory to another location.
3. Copy all the backup files to the database location.
4. Start the application. It finds no index and rebuilds one from the restored database.
5. Follow `GET /api/index/status` until `rebuilding` is false and `pending` approaches zero. Searches return few or no results until then.

Always remove the old index. It may contain pages that are newer than the backup or that the backup does not contain.

Pages that were crawled after the backup are lost, and their sites are visited again when a job reaches them.

## Recovery

| Problem | What happens and what to do |
| --- | --- |
| The process is killed or the machine restarts | Start the application again. Saved pages are kept. Pages that were in progress are retried when their lease expires, which takes up to two minutes by default. Index changes that were not confirmed are applied again. |
| The index is missing | The application rebuilds it at start-up. |
| The index is damaged, or comes from an incompatible version | Stop the application, move the index directory away and start again. |
| Search results look incomplete | Request a rebuild with `POST /api/index` and `{"action":"rebuild"}`. Searches use the old index until the new one is ready. |
| The database is damaged | Restore a backup. |
| A start-up error mentions migration history | The database was created by a newer or modified version. Use that version, or restore a backup that matches the older version. |

## Upgrade and rollback

Database migrations run at start-up and are not reversible. An older version refuses to open a database that a newer version has migrated.

1. Make a backup and keep the current application files.
2. Stop the application, replace its files and start it.
3. Check readiness, index status and a few searches.

To roll back, stop the new version, [restore](#restore) the backup and start the previous version. Anything crawled after the upgrade is lost, so check the new version before you start large crawls.

Hearth Search does not import data from other search engines. A new installation starts empty and is filled by crawling. Administration starts a public-web crawl from the seed URLs you enter. Set a [page budget](features/crawl-administration.md#crawl-budget) that matches the disk and time you can give the instance. One instance cannot copy the entire internet.

## Known limits

- Only one instance can use a database and an index. There is no replication or automatic failover.
- The `index_changes` table keeps one small row for each document version and is not pruned. Include this growth in disk planning.
- There is no backup while the application is running.
- Crawled pages remain stored until they are replaced. There is no command to delete a page or a site.
- Lucene.NET 4.8 is a beta release. The version is pinned.
- Windows x64 and Linux x64 have been tested. Linux arm64 has not.
- Measurements cover up to 100,000 documents. Larger collections have not been tested.
