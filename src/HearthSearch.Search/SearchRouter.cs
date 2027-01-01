using System.Diagnostics;
using HearthSearch.Core.Crawling;
using HearthSearch.Core.Search;

namespace HearthSearch.Search;

public sealed class SearchRouter(ISearchService local, ILiveSearchProvider peer, IUrlNormalizer urls)
{
    public async Task<(SearchResponse Response, bool Fallback)> RouteAsync(
        SearchRequest request, SearchMode mode, string engine, CancellationToken token)
    {
        if (mode == SearchMode.Local)
            return (await local.SearchAsync(request, token), false);

        long started = Stopwatch.GetTimestamp();
        var remote = request.Type switch
        {
            SearchType.Images => peer.ImagesAsync(engine, request, token),
            SearchType.Videos => peer.VideosAsync(engine, request, token),
            _ => peer.WebAsync(engine, request, token)
        };
        var primary = mode == SearchMode.Blended ? local.SearchAsync(request, token) : null;
        var live = await remote;
        token.ThrowIfCancellationRequested();
        var result = live == null ? await (primary ?? local.SearchAsync(request, token))
            : primary == null ? live : Merge(await primary, live);

        return (result with { TookMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds }, live == null);
    }

    // Fuse ranks within the requested page. Lucene scores from separate corpora are not comparable.
    private SearchResponse Merge(SearchResponse localPage, SearchResponse live)
    {
        var scores = new Dictionary<string, (SearchHit Hit, double Rank, int Order)>(StringComparer.Ordinal);
        Add(localPage);
        Add(live);
        var hits = scores.Values.OrderByDescending(x => x.Rank).ThenBy(x => x.Order)
            .Select(x => x.Hit with { Score = x.Rank }).ToArray();
        int size = localPage.PerPage + live.PerPage;
        bool more = localPage.HasMore || live.HasMore;
        return localPage with
        {
            Results = hits, Cached = false, PerPage = size,
            Total = hits.Length, HasMore = more,
            TotalIsCapped = more || localPage.Page > 1 || localPage.TotalIsCapped || live.TotalIsCapped
        };


        void Add(SearchResponse page)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < page.Results.Count; i++)
            {
                var hit = page.Results[i];
                string url = hit switch { WebHit web => web.Url, ImageHit image => image.Src, VideoHit video => video.Src, _ => "" };
                string key = urls.Normalize(url)?.AbsoluteUri ?? url;
                if (!seen.Add(key)) continue;
                double rank = 1d / (61 + i);
                scores[key] = scores.TryGetValue(key, out var existing)
                    ? (existing.Hit, existing.Rank + rank, existing.Order)
                    : (hit, rank, scores.Count);
            }
        }
    }
}
