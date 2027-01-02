# Durable crawl frontier, HTTP fetching and page extraction

The crawler keeps a persistent queue of URLs, called the frontier. It schedules visits by host, checks each destination and saves the extracted content for indexing. The design covers [issue 8](https://github.com/bolorundurowb/hearth-search/issues/8), [issue 9](https://github.com/bolorundurowb/hearth-search/issues/9) and [issue 10](https://github.com/bolorundurowb/hearth-search/issues/10).

The [administration API](search-api.md#administration) schedules crawls from one or more seed URLs. Set `allowExternal` to follow eligible public `http` and `https` links onto other hosts. Destination checks, robots rules and host limits still apply, including after redirects. Existing site-scoped jobs keep the scope stored when they were created. [Issue 100](https://github.com/bolorundurowb/hearth-search/issues/100) covers this discovery behaviour. [Crawl administration](crawl-administration.md) describes repeat intervals, excluded paths, excluded hosts and failure records. During extraction, adjacent block elements are separated by whitespace so that minified HTML preserves word boundaries in snippets. Inline formatting retains words split across tags. Existing content picks up this change on re-extraction.

## Durable crawl frontier and job lifecycle

`ICrawlFrontier` (`HearthSearch.Core.Crawling`) and `AsyncCrawlFrontier` (`HearthSearch.Infrastructure.Persistence`) provide durable crawl jobs and URL scheduling backed by embedded Turso.

- **Job lifecycle.** `CreateJobAsync` creates a running job and enqueues its seed URLs atomically; repeated calls with the same job ID return the existing job. Jobs support `PauseJobAsync`, `ResumeJobAsync` and `CancelJobAsync`. Cancelling a job invalidates its pending and leased URLs and records final statistics so later jobs can re-enqueue those URLs.
- **Host-aware leasing.** `LeaseAsync` recovers expired leases first, then leases due URLs from running jobs while rotating across hosts and enforcing `Crawling:PerHostConcurrency`. Within each host, URLs are ordered by descending priority and earliest due time.
- **Leases, retries and recovery.** Each lease carries a unique token. `RenewAsync`, `CompleteAsync`, `FailAsync` and `ReleaseAsync` only succeed if the token still matches. Retryable failures use bounded exponential backoff with jitter (respecting server `Retry-After` delays when longer) up to `Crawling:MaximumAttempts`. `ReleaseAsync` returns unattempted work to the queue without incrementing the attempt count.
- **Schema migration 2.** `FrontierSchedulingSchema` adds the `frontier_host` index on `crawl_frontier(status, host, priority DESC, due_at)` and the `accepted_urls` column on `crawl_jobs` to enforce page limits without scanning all frontier rows. The count never decreases, so the queue of a job cannot grow past its [page budget](crawl-administration.md#crawl-budget). A job without a depth limit stores a null `MaximumDepth`.
- **Worker and connection handling.** Frontier operations run on a dedicated single-writer database worker queue and keep one idle connection open so Turso does not replay its transaction log on every operation. When more than 1,000 URLs are due, the list of due hosts is reused for a short time instead of being read for every lease.

## Asynchronous HTTP fetching and crawl policies

`ICrawlFetcher` (`HearthSearch.Core.Crawling`) and `CrawlHttpFetcher` (`HearthSearch.Crawling`) implement bounded, policy-compliant HTTP fetching.

- **Destination and redirect validation.** `DestinationValidator` restricts URLs to `http`/`https` without credentials and blocks private, loopback, link-local, multicast and unspecified IPv4/IPv6 addresses (including IPv4-mapped IPv6 addresses) unless the host is listed in `Crawling:AllowedInternalHosts`. A `SocketsHttpHandler.ConnectCallback` re-validates resolved addresses at connection time to prevent DNS rebinding. Redirects are handled manually up to `Crawling:MaximumRedirects`, validating scope, destination and `robots.txt` on every hop. When `AllowExternal` is set, scope checks allow other public hosts and still reject private destinations. `ExcludedHosts` refuses a host and its subdomains even when external hosts are allowed.
- **Robots policy.** `RobotsPolicy` and `RobotsRules` fetch and cache `/robots.txt` per origin for `Crawling:RobotsCacheDuration`, supporting `User-agent`, `Allow`, `Disallow`, `Crawl-delay`, `*` wildcards and `$` end anchors with longest-match precedence.
- **Concurrency and rate limits.** `HostRateLimiter` enforces `Crawling:GlobalFetchConcurrency`, `Crawling:PerHostConcurrency` and per-host minimum delays (the greater of `Crawling:PerHostMinimumDelay` and any robots `Crawl-delay`). `RobotsPolicy` keeps rules for up to 10,000 origins. Above that it drops the tenth that expires first and fetches those rules again when needed.
- **Conditional requests, size limits and cancellation.** The fetcher sends `If-None-Match` and `If-Modified-Since`, returns `NotModified` on `304`, parses `Retry-After` on `429`/`503`, enforces `Crawling:MaximumResponseBytes` while streaming, and honours `Crawling:RequestTimeout` and caller cancellation tokens.

## Content, link and media extraction

- **URL normalisation.** `UrlNormalizer` resolves relative URLs, lowercases scheme and host, removes default ports and fragments, strips common tracking parameters (`utm_*`, `fbclid`, `gclid`, `dclid`, `msclkid`, `mc_cid`, `mc_eid`, `igshid`, `ref`, `ref_src`), and sorts remaining query parameters deterministically.
- **Exact and near-duplicate hashing.** `ContentHasher` computes SHA-256 over whitespace-normalised text for exact deduplication and a 64-bit SimHash over word tokens and 3-word shingles with Hamming-distance comparison for near-duplicate detection.
- **AngleSharp extraction.** `AngleSharpPageExtractor` uses `AngleSharp` 1.11.4 (MIT) to extract canonical URL, title, language, description, favicon, headings, list items, deduplicated outbound links, images, videos and cleaned body text (excluding `script`, `style`, `noscript`, `template` and `svg`).

## Continuous crawling

After migration, the API starts `CrawlWorker`. `GlobalFetchConcurrency` limits the number of attempts in progress until the worker saves each result. `BoundedStageCapacity` limits queued responses and `ParseWorkers` limits parallel extraction from UTF-8 HTML.

The worker renews each lease halfway through `LeaseDuration`. On shutdown, it stops accepting work, releases cancelled fetches and finishes saving accepted pages. If the process stops unexpectedly, the next worker can reclaim expired leases.

The frontier writer verifies the token and commits the document, metadata, links, media, outbox event, in-scope discoveries and next due time together. Successful URLs return to pending after the site's repeat interval, or after RefreshInterval (30 days by default) when the job has none, so continuous jobs remain running until paused or cancelled. A 304 advances fetched_at without a new version. Rate limits use the longer of Retry-After and frontier backoff.

RecoveryTests kills the API during a fetch and checks that the next process finishes the crawl. It also checks that graceful shutdown leaves no leased URLs and does not count an interrupted attempt. Restart tests cover expired tokens, malformed HTML, conditional refresh and media persistence. A scripted fetcher exercises a 429 followed by success. Destination tests cover explicit internal host exceptions and redirect restrictions.

## Verification

- `dotnet restore HearthSearch.slnx --locked-mode`
- `pwsh -NoProfile -File scripts/check-dependency-licenses.ps1` (48 locked NuGet package versions verified)
- `dotnet build HearthSearch.slnx --configuration Release --no-restore`
- `dotnet test --solution HearthSearch.slnx --configuration Release --no-build --no-restore` (81 unit and integration tests passed)
