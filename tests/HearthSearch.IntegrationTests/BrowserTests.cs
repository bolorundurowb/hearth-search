using System.Net;
using System.Net.Http.Json;
using HearthSearch.Api;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Search;
using HearthSearch.Crawling;
using HearthSearch.Infrastructure;
using HearthSearch.Search;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HearthSearch.IntegrationTests;

public sealed class BrowserTests
{
    [Fact]
    public async Task HttpContractsValidateInputAndProtectWrites()
    {
        using var directory = new TemporaryDirectory();
        var key = Guid.NewGuid().ToString("N");
        await using var app = Program.BuildApplication([
            "--urls", "http://127.0.0.1:0", "--Browser:AdminToken", key,
            "--Database:Path", Path.GetRelativePath(Environment.CurrentDirectory, Path.Combine(directory.Path, "app.db")),
            "--Indexing:Path", Path.Combine(directory.Path, "index")]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        await app.StartAsync(token);
        var address = Assert.Single(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);
        using var client = new HttpClient { BaseAddress = new Uri(address + "/api/") };
        foreach (var type in new[] { "web", "images", "videos" })
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("search?q=test&type=" + type, token)).StatusCode);
        foreach (var parameter in new[] { "page=0", "page=101", "type=bad", "mode=unknown", "type=videos&page=2" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("search?q=test&" + parameter, token)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("search?q=test&mode=live", token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("autocomplete?q=te", token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("click", new { rank = 1 }, token)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("crawl/unknown", token)).StatusCode);
        var refresh = new { action = "refresh" };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("index", refresh, token)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", key);
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("index", refresh, token)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync("crawl", new { seed = "http://127.0.0.1/" }, token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("crawl/unknown", token)).StatusCode);
        await app.StopAsync(token);
    }

    [Theory]
    [InlineData(SearchType.Web, "google")]
    [InlineData(SearchType.Images, "google+images")]
    [InlineData(SearchType.Videos, "google+videos")]
    public async Task ExplicitEngineUsesOnlyOneCategoryAndEncodesContent(SearchType type, string expected)
    {
        var handler = new Gateway();
        using var provider = Create(handler);
        var router = new SearchRouter(new Local(), provider, new UrlNormalizer());
        var request = new SearchRequest("red oven", type, PrivacyScope: "private-id");
        var (result, fallback) = await router.RouteAsync(request, SearchMode.Live, "Google", CancellationToken.None);
        Assert.False(fallback);
        Assert.Contains("engines=" + expected + "&", handler.Form);
        Assert.DoesNotContain("categories=", handler.Form);
        Assert.DoesNotContain("private-id", handler.Form);
        Assert.Contains("safesearch=2", handler.Form);
        var hit = Assert.Single(result.Results);
        Assert.Equal("Google", hit.Source);
        if (type == SearchType.Web) Assert.DoesNotContain("<", Assert.IsType<WebHit>(hit).Snippet);
        if (type == SearchType.Images) Assert.Equal("https://example.org/a.jpg", Assert.IsType<ImageHit>(hit).Src);
        if (type == SearchType.Videos) Assert.IsType<VideoHit>(hit);
    }

    [Fact]
    public async Task DuckDuckGoUsesTheConfiguredIdentifier()
    {
        var handler = new Gateway { DuckDuckGo = true };
        using var provider = Create(handler);
        var result = await provider.WebAsync("DuckDuckGo", new("bread"), CancellationToken.None);
        Assert.Contains("engines=duckduckgo&", handler.Form);
        Assert.Equal("DuckDuckGo", Assert.Single(result!.Results).Source);
    }

    [Fact]
    public async Task BlendingFusesDuplicateUrlsWithoutChangingLocalResults()
    {
        var handler = new Gateway();
        using var provider = Create(handler);
        var router = new SearchRouter(new Local(), provider, new UrlNormalizer());
        var request = new SearchRequest("oven");
        var (local, _) = await router.RouteAsync(request, SearchMode.Local, "Google", CancellationToken.None);
        Assert.Equal(0, handler.Requests);
        var (blended, fallback) = await router.RouteAsync(request, SearchMode.Blended, "Google", CancellationToken.None);
        Assert.False(fallback);
        Assert.Equal("local", Assert.Single(blended.Results).Source);
        Assert.Equal(2d / 61, blended.Results[0].Score);
        Assert.Equal(5, local.Results[0].Score);
        Assert.Null(await provider.WebAsync("DuckDuckGo", request, CancellationToken.None));
        Assert.Null(await provider.WebAsync("Google", new("!bing example"), CancellationToken.None));
        Assert.Equal(2, handler.Requests);
    }

    [Fact]
    public async Task FailureOpensCircuitAndFallsBackWithoutMaskingCancellation()
    {
        var handler = new Gateway { Fail = true };
        using var provider = Create(handler);
        var router = new SearchRouter(new Local(), provider, new UrlNormalizer());
        for (int i = 0; i < 5; i++)
        {
            var (result, fallback) = await router.RouteAsync(new("oven"), SearchMode.Live, "Google", CancellationToken.None);
            Assert.True(fallback);
            Assert.Equal("local", Assert.Single(result.Results).Source);
        }
        Assert.Equal(4, handler.Requests);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.WebAsync("Google", new("oven"), new CancellationToken(true)));
    }

    [Fact]
    public async Task SaturationFallsBackImmediatelyAndTimeoutReleasesSlot()
    {
        var handler = new Gateway { Stall = true };
        // The second call must run while the first still holds the slot, even on a busy machine.
        using var provider = Create(handler, timeoutMs: 1000);
        var first = provider.WebAsync("Google", new("oven"), CancellationToken.None);
        Assert.Null(await provider.WebAsync("Google", new("oven"), CancellationToken.None));
        Assert.Null(await first);
        handler.Stall = false;
        Assert.NotNull(await provider.WebAsync("Google", new("oven"), CancellationToken.None));
        Assert.Equal(3, handler.Requests);
    }

    private static SearxProvider Create(Gateway handler, int timeoutMs = 250) => new(new HttpClient(handler), new BrowserOptions
    {
        AllowForwarding = true, Gateway = new Uri("https://search.example"), LiveConcurrency = 1, TimeoutMs = timeoutMs,
        Engines = [new() { Name = "Google", Web = "google", Images = "google images", Videos = "google videos" },
            new() { Name = "DuckDuckGo", Web = "duckduckgo" }]
    }, TimeProvider.System);

    private sealed class Gateway : HttpMessageHandler
    {
        public int Requests;
        public bool Fail;
        public bool Stall;
        public bool DuckDuckGo;
        public string Form = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            if (request.RequestUri!.AbsolutePath == "/config")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new
                {
                    engines = new[] { "google", "google images", "google videos", "duckduckgo" }
                        .Select(name => new { name, enabled = name != "duckduckgo" || DuckDuckGo })
                }) };
            if (Fail) return new(HttpStatusCode.ServiceUnavailable);
            if (Stall) await Task.Delay(Timeout.Infinite, token);
            Form = await request.Content!.ReadAsStringAsync(token);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new
            {
                results = new[]
                {
                    new { title = "Oven", url = "https://example.org/?utm_source=test", content = "<script>", img_src = "https://example.org/a.jpg" },
                    new { title = "Invalid", url = "javascript:invalid", content = "", img_src = "" }
                }
            }) };
        }
    }

    private sealed class Local : ISearchService
    {
        public Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken token) =>
            Task.FromResult(new SearchResponse(request.Query, request.Type, 1, 10, 1, false,
                [new WebHit("Oven", "https://example.org/", "example.org", null, "", 5, "local")], null, 1, false, 0));
        public Task<IReadOnlyList<string>> SuggestAsync(SuggestionRequest request, CancellationToken token) =>
            throw new NotSupportedException();
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("hearth-web-").FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }
}
