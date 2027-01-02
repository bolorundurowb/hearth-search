# Operator alerts and audit trail

Open **Administration → Operations** (`#/admin?view=Operations`) to check active incidents, recent recoveries and administrative changes. [Operator access](access-control.md) is required. The page refreshes every five seconds while visible. [Issue 64](https://github.com/bolorundurowb/hearth-search/issues/64) covers this feature.

## Respond to an alert

**Overview** shows unacknowledged incidents. Choose **Review alert** and investigate before acknowledging. **Acknowledge** removes the warning from Overview for all operators. It leaves the incident open and monitoring continues across restarts. Operations shows the acknowledgement time and the eventual recovery time. Overview also shows recent recoveries for five minutes.

| Condition | Trigger | Response and recovery |
| --- | --- | --- |
| Crawl | At least 5 recorded failures in the last five minutes across jobs | Review [Sites](crawl-administration.md#sites-and-failures) for recurring failures and check scope, connectivity and policies. Pause affected jobs if necessary. The alert clears when the rolling count drops below the threshold. |
| Index lag | At least 1,000 unprocessed index changes | Check disk space, logs and index failures. Apply pending changes from **Search index**. The alert clears once the backlog falls below the threshold. |
| Rebuild | One failed rebuild attempt | Check free space, permissions and service logs. The worker retries a pending rebuild. Verify the generation in **Search index**. Only a successful rebuild clears this incident. See [index recovery](lucene-index-schema.md#rebuild-and-loss-recovery). |

The service samples crawl failures and index lag every ten seconds. It counts the retained failure history, up to 20 failures per job. A drop in failures can mean that visits stopped. Index lag counts pending changes. The rebuild counter tracks consecutive failures since process start or the last successful rebuild. Shutdown cancellation does not count.

Each condition has one active incident per instance. An incident opens once, closes once and can recur with a new ID. The service logs a warning on opening and an information message on recovery. Route those structured logs to your monitoring system for off-site delivery. There is no direct email or webhook delivery. Monitor process health and database availability separately because an offline instance cannot record or display alerts.

## Configuration and retention

Set these environment variables and restart the service. Defaults apply when omitted.

| Variable | Default | Range |
| --- | ---: | ---: |
| `Browser__CrawlFailureThreshold` | 5 | 1–1,000 |
| `Browser__IndexLagThreshold` | 1,000 | 1–100,000 |
| `Browser__RebuildFailureThreshold` | 1 | 1–100 |
| `Browser__AuditRetentionDays` | 30 | 1–365 |

The retention period applies from the start of an administrative action or the recovery of an incident. Active incidents remain until recovery. Expired rows disappear from reads immediately. Cleanup runs at startup and once a minute in batches of up to 500 rows per table. Protect database files, backups and logs and set their retention separately.

[Migration 10](database-schema.md) adds the journal and incident tables and indexes failure times. Back up the stopped instance before upgrading. Older builds reject the new migration history. Restore the previous backup before rolling back. No search index rebuild is required.

## Audit trail

The audit trail shows the latest 100 changes. Each entry records a UTC timestamp, the authenticated operator name or **Administrator token**, a fixed action label and an outcome. The browser displays local time. A shared token cannot identify a particular person. Use named accounts for individual attribution.

The journal covers crawl creation, scheduling and state changes, crawl defaults, provider controls, document removal, index refresh and rebuild requests, report moderation, analytics deletion, session revocation and alert acknowledgement. It excludes reads, crawl previews, document inspection, failed authentication and requests rejected before the endpoint filter runs. It stores no credentials, target identifiers, URLs, queries, raw request bodies or exception messages.

Before dispatching a change, the API commits a **Pending** row. If that write fails, the handler does not run. A separate write records **Succeeded**, **Accepted**, **Rejected**, **Interrupted** or **Failed**. Accepted means work was requested. Check the job or index for completion. An interruption or a row left pending after a crash or finalisation failure requires checking current state before retrying. Anyone with write access to the database can alter this journal.

## API and verification

- `GET /api/operations` returns thresholds, retention, up to 50 incidents with active ones first and up to 100 audit entries. `?summary=true` returns up to four incidents and omits audit entries. Times are Unix milliseconds.
- `POST /api/alerts/{id}/acknowledge` needs no body. It returns 204 for an open incident and 409 if the ID is unknown, already acknowledged or recovered. Refresh before retrying.

The integration tests use temporary Turso databases, simulate a blocked index generation switch and verify recovery after the obstruction is removed. They cover concurrent sampling, restart, expiry, authorisation, redaction and actor attribution. The browser suite checks keyboard acknowledgement and recovery notices using a simulated incident, and checks the live Operations view in both themes at 360 and 1280 pixels.

Verification on Windows on 2 January 2027 passed all 250 .NET tests and 26 Chrome tests. The Release build completed with nine existing nullable-reference warnings. The licence audit verified 49 locked packages.
