using System.Globalization;
using System.Net;
using System.Text.Json;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Search;

namespace HearthSearch.Infrastructure;

// A privately configured SearXNG origin handles engine-specific access. Never follow redirects.
public sealed class SearxProvider(HttpClient client, BrowserOptions options, TimeProvider clock) : ILiveSearchProvider, IDisposable
{
    private sealed class Circuit
    {
        public long RetryAt;
        public int Failures;
        public volatile string LastResult = "Unknown";
    }

    public string Health(string engine)
    {
        if (!circuits.TryGetValue(engine, out var circuit)) return "Unknown";
        return clock.GetUtcNow().Ticks < Interlocked.Read(ref circuit.RetryAt) ? "Cooling down" : circuit.LastResult;
    }

    private readonly SemaphoreSlim slots = new(options.LiveConcurrency);
    private readonly Dictionary<string, Circuit> circuits = options.AllowForwarding
        ? options.Engines.ToDictionary(e => e.Name, _ => new Circuit()) : [];
    private readonly SemaphoreSlim discovery = new(1);
    private sealed record Catalogue(DateTimeOffset Expires, HashSet<string> Engines);
    private volatile Catalogue? catalogue;

    // Unknown engine IDs can trigger a gateway's defaults. Fail closed before sending any search text.
    private async Task<bool> EnabledAsync(string engine, CancellationToken token)
    {
        if (catalogue is { } cached && cached.Expires > clock.GetUtcNow())
            return cached.Engines.Contains(engine);
        await discovery.WaitAsync(token);
        try
        {
            if (catalogue is null || catalogue.Expires <= clock.GetUtcNow())
            {
                using var response = await client.GetAsync(new Uri(options.Gateway!, "/config"), token);
                response.EnsureSuccessStatusCode();
                using var config = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token),
                    cancellationToken: token);
                var root = config.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("engines", out var engines) ||
                    engines.ValueKind != JsonValueKind.Array) throw new JsonException();
                var enabled = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in engines.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && Text(item, "name") is { } id &&
                        item.TryGetProperty("enabled", out var flag) && flag.ValueKind == JsonValueKind.True)
                        enabled.Add(id);
                catalogue = new Catalogue(clock.GetUtcNow().AddMinutes(1), enabled);
            }
            return catalogue.Engines.Contains(engine);
        }
        finally { discovery.Release(); }
    }

    public Task<SearchResponse?> WebAsync(string engine, SearchRequest request, CancellationToken token) =>
        FetchAsync(engine, request, SearchType.Web, token);

    public Task<SearchResponse?> ImagesAsync(string engine, SearchRequest request, CancellationToken token) =>
        FetchAsync(engine, request, SearchType.Images, token);

    public Task<SearchResponse?> VideosAsync(string engine, SearchRequest request, CancellationToken token) =>
        FetchAsync(engine, request, SearchType.Videos, token);

    private async Task<SearchResponse?> FetchAsync(string name, SearchRequest request, SearchType type, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // SearXNG bang syntax can redirect queries or override the selected engine.
        if (!options.AllowForwarding || request.Query.IndexOfAny(['!', '&', '<', '>']) >= 0 ||
            options.Engines.FirstOrDefault(e => e.Name == name)?.For(type) is not string engine)
            return null;
        var circuit = circuits[name];
        if (clock.GetUtcNow().Ticks < Interlocked.Read(ref circuit.RetryAt) || !slots.Wait(0))
            return null;

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(options.TimeoutMs);
            if (!await EnabledAsync(engine, deadline.Token))
            {
                circuit.LastResult = "Unavailable";
                return null;
            }
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["q"] = request.Query, ["format"] = "json", ["engines"] = engine,
                ["pageno"] = request.Page.ToString(CultureInfo.InvariantCulture),
                ["safesearch"] = request.SafeSearch ? "2" : "0",
                ["language"] = string.IsNullOrEmpty(request.Language) ? "auto" : request.Language
            });
            using var response = await client.PostAsync(new Uri(options.Gateway!, "/search"), form, deadline.Token);
            response.EnsureSuccessStatusCode();
            using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(deadline.Token),
                cancellationToken: deadline.Token);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("results", out var results) ||
                results.ValueKind != JsonValueKind.Array ||
                (root.TryGetProperty("unresponsive_engines", out var failed) && failed.ValueKind == JsonValueKind.Array &&
                    failed.GetArrayLength() > 0 && results.GetArrayLength() == 0))
                throw new JsonException();

            var hits = new List<SearchHit>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in results.EnumerateArray())
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (hits.Count == 100) break;
                if (row.ValueKind != JsonValueKind.Object || Url(row, "url") is not { } page) continue;
                string title = Text(row, "title") ?? page;
                string? thumb = Url(row, "thumbnail_src") ?? Url(row, "thumbnail");
                double score = 1d / (hits.Count + 1);
                if (type == SearchType.Images)
                {
                    if (Url(row, "img_src") is { } src && seen.Add(src))
                        hits.Add(new ImageHit(src, thumb ?? src, title, null, null, page, score, name));
                }
                else if (seen.Add(page))
                {
                    if (type == SearchType.Videos)
                        hits.Add(new VideoHit(page, "video", thumb, title, null, page, score, name));
                    else
                        hits.Add(new WebHit(title, page, new Uri(page).IdnHost, null,
                            WebUtility.HtmlEncode(Text(row, "content") ?? ""), score, name));
                }
            }
            if (hits.Count == 0 && results.GetArrayLength() > 0) throw new JsonException();
            circuit.LastResult = "Available";
            Interlocked.Exchange(ref circuit.Failures, 0);
            bool more = type == SearchType.Web && request.Page < 100 && hits.Count > 0 &&
                (!root.TryGetProperty("number_of_results", out var total) || total.ValueKind != JsonValueKind.Number ||
                 !total.TryGetInt64(out var estimate) || estimate <= 0 || estimate > request.Page * hits.Count);
            return new SearchResponse(request.Query, type, request.Page, hits.Count, hits.Count, more,
                hits, null, 0, false, 0) { HasMore = more };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            circuit.LastResult = "Unavailable";
            if (Interlocked.Increment(ref circuit.Failures) >= 3)
                Interlocked.Exchange(ref circuit.RetryAt, clock.GetUtcNow().AddSeconds(30).Ticks);
            return null;
        }
        finally { slots.Release(); }
    }

    private static string? Text(JsonElement row, string key) =>
        row.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static string? Url(JsonElement row, string key) =>
        Uri.TryCreate(Text(row, key), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
        uri.UserInfo.Length == 0 ? uri.AbsoluteUri : null;

    public void Dispose()
    {
        client.Dispose();
        slots.Dispose();
        discovery.Dispose();
    }
}
