## Search locally

On a local instance, open [a sample query](http://localhost:4327/api/search?q=bread) or send the following request.

```sh
curl 'http://localhost:4327/api/search?q=bread&type=web&page=1&safeSearch=true'
```

URL-encode search terms. Use `hasMore` to decide whether to request another web page. Images and videos use page 1 only.

| Request | Purpose |
| --- | --- |
| `GET /api/settings` | Read available engines and feature flags |
| `GET /api/autocomplete?q=br` | Get local suggestions |
| `GET /api/index/status` | Monitor pending changes and rebuilds |
| `POST /api/crawl` | Start a crawl with a seed URL and limits. `seeds` may add more starting URLs. Set `allowExternal` to follow other public hosts. |
| `GET /api/crawl` | Protected health overview and paginated jobs |
| `GET /api/crawl/{id}/progress` | Inspect crawl progress |
| `PUT /api/crawl/{id}/schedule` | Edit recurring visits |
| `POST /api/reports` | Submit a bounded result report when enabled |
| `POST /api/crawl/{id}/cancel` | Cancel a crawl |
| `GET /api/configuration` | Protected, read-only effective settings |
| `POST /api/index` | Request a refresh or rebuild |

Crawl routes and index actions require an `Authorization: Bearer <token>` header. Keep tokens out of URLs. See the [request contracts](https://github.com/bolorundurowb/hearth-search/blob/master/docs/features/search-api.md) for request bodies, limits and external forwarding requirements.


See [advanced filters and report access](https://github.com/bolorundurowb/hearth-search/blob/master/docs/features/search-api.md) and [crawl management contracts](https://github.com/bolorundurowb/hearth-search/blob/master/docs/features/crawl-administration.md#api).
