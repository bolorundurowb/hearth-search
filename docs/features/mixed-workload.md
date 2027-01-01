# Mixed search and crawl workload

This page reports how Hearth Search performs when it crawls, indexes and answers searches at the same time. It covers [issue 28](https://github.com/bolorundurowb/hearth-search/issues/28) and the sustained load in [issue 30](https://github.com/bolorundurowb/hearth-search/issues/30).

## What the benchmark does

The benchmark starts the complete application and sends requests to its HTTP API.

1. It imports synthetic documents and waits for the first index.
2. It checks relevance with 50 judged queries.
3. It serves an endless website on several loopback addresses. Each address counts as a separate host, so the normal limit of two requests per second for each host stays in force.
4. It crawls that site while it sends searches at a fixed rate. A slow response does not delay the next request, so waiting time is included in the results. The searches mix common and rare words, phrases, exclusions, site and file type filters, and images.
5. Once a second, it takes the newest crawled page and measures the time until a search finds it.
6. It stops the application and checks the database. No URL may remain leased or be lost, and every document version must have an index change.
7. It starts the application again and checks that the index and the database contain the same number of documents.

The command fails if a request, an index operation or one of these checks fails.

```sh
dotnet run --project tests/HearthSearch.Benchmarks -c Release -- --mixed 100000 60 20 16
```

The values are the number of documents, minutes, searches per second and crawl hosts.

## Improvements made

The first runs showed that the crawl slowed down and searches became slower as the run continued. These changes removed the causes.

| Cause | Change |
| --- | --- |
| `AUTOINCREMENT` on `index_changes` took about 1.1 ms for each row and made writers conflict. | Migration 3 removes it. |
| Read-only database work used `BEGIN CONCURRENT`, which writes to disk when it starts and ends. | Reads use an ordinary snapshot transaction. |
| The index worker stopped to commit after each batch and confirmed changes one at a time. | It keeps working between commits and confirms changes in bulk. |
| Lucene.NET tracks every copy of a memory-mapped file, which made garbage collection slow. | The index reads files by position. |
| The crawler counted or listed the whole queue for each page. | It counts only when needed and reuses the list of due hosts for large queues. |
| Old PageRank generations were kept. | They are deleted when a new one is published. |

On Windows x64 with 100,000 documents, 20 searches per second and 16 hosts, the file access change had the following effect over 3.5 minutes:

| Measurement | Memory-mapped | By position |
| --- | ---: | ---: |
| Search p50 | 18.4 ms | 18.0 ms |
| Search p95 | 129.1 ms | 26.4 ms |
| Search p99 | 229.1 ms | 32.5 ms |
| Total garbage collection pause | 82.5 s | 6.9 s |
| Working set | 544 MiB | 247 MiB |

Before the snapshot reads, the crawl fell from about 30 to between 13 and 19 pages per second. Afterwards it stayed at 30.5, close to the limit of 32 that the 16 hosts allow. [Transactional persistence](transactional-persistence.md#verification) lists the write throughput.

## One-hour run

A one-hour run used 100,000 documents, 20 searches per second, 16 crawl hosts and a PageRank calculation every 15 minutes. It ran in a Linux container limited to 4 CPUs and 8 GB of memory. The host machine was also running builds and tests during part of the run, although the container could use only 4 of its 20 processors.

| Measurement | Result |
| --- | ---: |
| Import | 6,589 documents/s |
| First index | 40.5 s |
| Relevance, NDCG@10 and recall@10 | 1.000 and 1.000 |
| Searches | 72,002, with 0 failed |
| Search p50 / p95 / p99 | 10.0 / 17.5 / 24.7 ms |
| Crawl-to-search lag p50 / p95 / p99 | 1,055 / 1,279 / 1,466 ms |
| Crawl rate | 31.2 pages/s over 112,454 pages |
| Graceful shutdown | 0.3 s |
| Largest number of waiting database operations | 15 |
| Working set | About 2.3 GiB after the first PageRank calculation; mean 2,290 MiB in the second quarter and 2,322 MiB in the last quarter; maximum 3,404 MiB |
| Database and index size at the end | 1,037 MiB and 691 MiB |

The speed targets were met. Search p95 stayed far below 100 ms, and lag p95 stayed below 5 seconds.

One index read failed at about 16 minutes, near the first PageRank calculation. Turso reported that the database was locked. The index worker counted one failure, waited, and recovered; pending changes returned to near zero within two minutes. Because the benchmark treats any index failure as a failed run, it stopped with an error after printing these numbers and before its final database and restart checks. So this run shows the sustained speed and recovery of the worker, but it does not prove the one-hour database and restart checks. Those checks are covered by the shorter run above and by the recovery tests, and the locked read still needs to be investigated.
