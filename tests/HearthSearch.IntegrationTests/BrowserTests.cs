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
using OmniAssert;

namespace HearthSearch.IntegrationTests;

public sealed class BrowserTests
{
    private sealed class SessionClock : TimeProvider
    {
        public TimeSpan Offset { get; set; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Offset;
    }

    [Fact]
    public async Task PrivateAccessChecksRolesExpiryRevocationAndRestart()
    {
        using var directory = new TemporaryDirectory();
        var key = Guid.NewGuid().ToString("N");
        var recovery = Guid.NewGuid().ToString("N");
        var clock = new SessionClock();
        var token = TestContext.Current.CancellationToken;
        const string name = "Ada";
        string original;
        await using (var app = Build("operator"))
        {
            using var client = await Connect(app);
            foreach (var path in new[] { "settings", "search?q=oven", "autocomplete?q=ov", "index/status", "crawl", "configuration", "reports" })
                Ensure.Must((await client.GetAsync(path, token)).StatusCode).Be(HttpStatusCode.Unauthorized);
            Ensure.Must((await client.PostAsJsonAsync("click", new { rank = 1 }, token)).StatusCode).Be(HttpStatusCode.Unauthorized);
            Ensure.Must((await client.PostAsJsonAsync("session", new { name, key = "wrong" }, token)).StatusCode).Be(HttpStatusCode.Unauthorized);
            original = await SignIn(client);
            Ensure.Must((await client.DeleteAsync("sessions/Other", token)).StatusCode).Be(HttpStatusCode.NoContent);
            var log = await client.GetFromJsonAsync<System.Text.Json.JsonElement>("operations", token);
            var change = log.GetProperty("audit")[0];
            Ensure.Must(change.GetProperty("actor").GetString()).Be(name);
            Ensure.Must(change.GetProperty("action").GetString()).Be("Revoke sessions");
            Ensure.Must(log.ToString().Contains(original) || log.ToString().Contains("Other")).BeFalse();
            Ensure.Must((await client.GetAsync("configuration", token)).StatusCode).Be(HttpStatusCode.OK);
            Ensure.Must((await client.GetStringAsync("configuration", token)).Contains(key)).BeFalse();
            await app.StopAsync(token);
        }

        await using var restarted = Build("search-only");
        using var reader = await Connect(restarted);
        reader.DefaultRequestHeaders.Authorization = new("Bearer", original);
        Ensure.Must((await reader.GetAsync("configuration", token)).StatusCode).Be(HttpStatusCode.Unauthorized);
        await SignIn(reader);
        Ensure.Must((await reader.GetAsync("search?q=oven", token)).StatusCode).Be(HttpStatusCode.OK);
        Ensure.Must((await reader.GetAsync("configuration", token)).StatusCode).Be(HttpStatusCode.Forbidden);
        Ensure.Must((await reader.PostAsJsonAsync("index", new { action = "refresh" }, token)).StatusCode).Be(HttpStatusCode.Forbidden);
        var page = new { url = "https://example.org/", id = "example", version = 1 };
        foreach (var path in new[] { "index/inspect", "index/remove" })
            Ensure.Must((await reader.PostAsJsonAsync(path, page, token)).StatusCode).Be(HttpStatusCode.Forbidden);
        Ensure.Must((await reader.GetAsync("operations", token)).StatusCode).Be(HttpStatusCode.Forbidden);
        Ensure.Must((await reader.PostAsync($"alerts/{Guid.NewGuid():N}/acknowledge", null, token)).StatusCode)
            .Be(HttpStatusCode.Forbidden);
        Ensure.Must((await reader.DeleteAsync("sessions/Ada", token)).StatusCode).Be(HttpStatusCode.Forbidden);
        using var admin = new HttpClient { BaseAddress = reader.BaseAddress };
        admin.DefaultRequestHeaders.Authorization = new("Bearer", recovery);
        Ensure.Must((await admin.DeleteAsync("sessions/Ada", token)).StatusCode).Be(HttpStatusCode.NoContent);
        Ensure.Must((await reader.GetAsync("settings", token)).StatusCode).Be(HttpStatusCode.Unauthorized);
        await SignIn(reader);
        Ensure.Must((await reader.DeleteAsync("session", token)).StatusCode).Be(HttpStatusCode.NoContent);
        Ensure.Must((await reader.GetAsync("index/status", token)).StatusCode).Be(HttpStatusCode.Unauthorized);
        await SignIn(reader);
        clock.Offset = TimeSpan.FromMinutes(16);
        Ensure.Must((await reader.GetAsync("search?q=test", token)).StatusCode).Be(HttpStatusCode.Unauthorized);
        await restarted.StopAsync(token);

        Microsoft.AspNetCore.Builder.WebApplication Build(string role) => Program.BuildApplication([
            "--urls", "http://127.0.0.1:0", "--Browser:AdminToken", recovery, "--Browser:RequireSignIn", "true",
            "--Browser:Users:0:Name", name, "--Browser:Users:0:Key", key, "--Browser:Users:0:Role", role,
            "--Database:Path", Path.Combine(directory.Path, "app.db"), "--Indexing:Path", Path.Combine(directory.Path, "index")], clock);

        async Task<HttpClient> Connect(Microsoft.AspNetCore.Builder.WebApplication app)
        {
            await app.StartAsync(token);
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.RequireSingle();
            return new HttpClient { BaseAddress = new Uri(address + "/api/") };
        }

        async Task<string> SignIn(HttpClient client)
        {
            using var response = await client.PostAsJsonAsync("session", new { name, key }, token);
            var data = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(token);
            string session = data.GetProperty("token").GetString()!;
            client.DefaultRequestHeaders.Authorization = new("Bearer", session);
            return session;
        }
    }

    [Fact]
    public async Task ProviderChangesPersistAndInvalidatePriorConsent()
    {
        using var directory = new TemporaryDirectory();
        var key = Guid.NewGuid().ToString("N");
        var token = TestContext.Current.CancellationToken;
        var disabled = new { name = "Example", enabled = false };
        var enabled = disabled with { enabled = true };
        const string search = "search?q=oven%21&mode=live";
        await using (var app = Build())
        {
            using var client = await Connect(app);
            Ensure.Must((await client.GetAsync("providers", token)).StatusCode).Be(HttpStatusCode.Unauthorized);
            Ensure.Must((await client.PutAsJsonAsync("providers", disabled, token)).StatusCode).Be(HttpStatusCode.Unauthorized);
            client.DefaultRequestHeaders.Authorization = new("Bearer", key);
            var list = await client.GetStringAsync("providers", token);
            Ensure.Must(list.Contains(key) || list.Contains("private-id")).BeFalse();
            Ensure.Must((await client.PutAsJsonAsync("providers", enabled with { name = "Other" }, token)).StatusCode)
                .Be(HttpStatusCode.Forbidden);
            Ensure.Must((await client.PutAsJsonAsync("providers", disabled, token)).StatusCode).Be(HttpStatusCode.OK);
            await app.StopAsync(token);
        }
        await using var restarted = Build();
        using var second = await Connect(restarted);
        second.DefaultRequestHeaders.Authorization = new("Bearer", key);
        second.DefaultRequestHeaders.Add("X-Hearth-Forward", "Example");
        Ensure.Must((await second.GetStringAsync("settings", token)).Contains("Example")).BeFalse();
        Ensure.Must((await second.GetAsync(search, token)).StatusCode).Be(HttpStatusCode.Forbidden);
        Ensure.Must((await second.PutAsJsonAsync("providers", enabled, token)).StatusCode).Be(HttpStatusCode.OK);
        Ensure.Must((await second.GetAsync(search, token)).StatusCode).Be(HttpStatusCode.Forbidden);
        var settings = await second.GetFromJsonAsync<System.Text.Json.JsonElement>("settings", token);
        var engine = settings.GetProperty("engines")[0];
        Ensure.Must(engine.GetProperty("images").GetBoolean()).BeTrue();
        Ensure.Must(engine.GetProperty("videos").GetBoolean()).BeFalse();
        Ensure.Must(engine.ToString().Contains("private-id")).BeFalse();
        second.DefaultRequestHeaders.Add("X-Hearth-Provider-Revision", engine.GetProperty("revision").GetString());
        // Bang syntax exercises fallback without contacting a gateway.
        using var response = await second.GetAsync(search, token);
        Ensure.Must(response.Headers.GetValues("X-Hearth-Fallback").Single()).Be("local");
        await restarted.StopAsync(token);

        Microsoft.AspNetCore.Builder.WebApplication Build() => Program.BuildApplication([
            "--urls", "http://127.0.0.1:0", "--Browser:AdminToken", key,
            "--Database:Path", Path.Combine(directory.Path, "app.db"), "--Indexing:Path", Path.Combine(directory.Path, "index"),
            "--Browser:Gateway", "https://gateway.example", "--Browser:AllowForwarding", "true",
            "--Browser:Engines:0:Name", "Example", "--Browser:Engines:0:Web", "private-id",
            "--Browser:Engines:0:Images", "private-images"]);

        async Task<HttpClient> Connect(Microsoft.AspNetCore.Builder.WebApplication app)
        {
            await app.StartAsync(token);
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.RequireSingle();
            return new HttpClient { BaseAddress = new Uri(address + "/api/") };
        }
    }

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
        var address = (app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses).RequireSingle();
        using var client = new HttpClient { BaseAddress = new Uri(address + "/api/") };
        foreach (var type in new[] { "web", "images", "videos" })
            Ensure.Must((await client.GetAsync("search?q=test&type=" + type, token)).StatusCode).Be(HttpStatusCode.OK);
        foreach (var parameter in new[] { "page=0", "page=101", "type=bad", "mode=unknown", "type=videos&page=2" })
            Ensure.Must((await client.GetAsync("search?q=test&" + parameter, token)).StatusCode).Be(HttpStatusCode.BadRequest);
        Ensure.Must((await client.GetAsync("search?q=test&mode=live", token)).StatusCode).Be(HttpStatusCode.Forbidden);
        Ensure.Must((await client.GetAsync("autocomplete?q=te", token)).StatusCode).Be(HttpStatusCode.OK);
        Ensure.Must((await client.PostAsJsonAsync("click", new { rank = 1 }, token)).StatusCode).Be(HttpStatusCode.NotFound);
        Ensure.Must((await client.GetAsync("crawl/unknown", token)).StatusCode).Be(HttpStatusCode.Unauthorized);
        var refresh = new { action = "refresh" };
        Ensure.Must((await client.PostAsJsonAsync("index", refresh, token)).StatusCode).Be(HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Authorization = new("Bearer", key);
        Ensure.Must((await client.PostAsJsonAsync("index", refresh, token)).StatusCode).Be(HttpStatusCode.Accepted);
        Ensure.Must((await client.PostAsJsonAsync("crawl", new { seed = "http://127.0.0.1/" }, token)).StatusCode).Be(HttpStatusCode.BadRequest);
        Ensure.Must((await client.GetAsync("crawl/unknown", token)).StatusCode).Be(HttpStatusCode.NotFound);
        await app.StopAsync(token);
    }

    [Fact]
    public async Task CrawlApiCreatesOpenWebJobsWhenRequested()
    {
        using var directory = new TemporaryDirectory();
        var key = Guid.NewGuid().ToString("N");
        await using var app = Program.BuildApplication([
            "--urls", "http://127.0.0.1:0", "--Browser:AdminToken", key,
            "--Database:Path", Path.GetRelativePath(Environment.CurrentDirectory, Path.Combine(directory.Path, "app.db")),
            "--Indexing:Path", Path.Combine(directory.Path, "index"),
            "--Crawling:AllowedInternalHosts:0", "127.0.0.1"]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        await app.StartAsync(token);
        var address = (app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses).RequireSingle();
        using var client = new HttpClient { BaseAddress = new Uri(address + "/api/") };
        client.DefaultRequestHeaders.Authorization = new("Bearer", key);

        var site = await client.PostAsJsonAsync("crawl", new { seed = "http://127.0.0.1/", maximumPages = 1, maximumDepth = 0 }, token);
        var open = await client.PostAsJsonAsync("crawl", new { seed = "http://127.0.0.1/open", allowExternal = true, maximumPages = 1, maximumDepth = 0 }, token);
        Ensure.Must(site.StatusCode).Be(HttpStatusCode.Accepted);
        Ensure.Must(open.StatusCode).Be(HttpStatusCode.Accepted);
        var siteJob = await site.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(token);
        var openJob = await open.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(token);
        Ensure.Must(siteJob.GetProperty("definition").GetProperty("scope").GetProperty("allowExternal").GetBoolean()).BeFalse();
        Ensure.Must(openJob.GetProperty("definition").GetProperty("scope").GetProperty("allowExternal").GetBoolean()).BeTrue();

        var many = await client.PostAsJsonAsync("crawl", new
        {
            seed = "http://127.0.0.1/a",
            seeds = new[] { "http://127.0.0.1/a", "http://127.0.0.1/b", "ftp://127.0.0.1/c" },
            allowExternal = true, maximumPages = 4, maximumDepth = 1
        }, token);
        Ensure.Must(many.StatusCode).Be(HttpStatusCode.BadRequest);
        var created = await client.PostAsJsonAsync("crawl", new
        {
            seed = "http://127.0.0.1/a",
            seeds = new[] { "http://127.0.0.1/b", "http://127.0.0.1/a" },
            allowExternal = true, maximumPages = 4, maximumDepth = 1
        }, token);
        Ensure.Must(created.StatusCode).Be(HttpStatusCode.Accepted);
        var job = await created.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(token);
        Ensure.Must(job.GetProperty("definition").GetProperty("seeds").GetArrayLength()).Be(2);
        await app.StopAsync(token);
    }

    [Fact]
    public async Task CrawlApiAppliesConfiguredPageBudgets()
    {
        using var directory = new TemporaryDirectory();
        var key = Guid.NewGuid().ToString("N");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = timeout.Token;
        var later = DateTimeOffset.UtcNow.AddDays(1);
        string id;
        await using (var app = Build(400, 500))
        {
            using var client = await Connect(app);
            const string path = "configuration/defaults";
            var auth = client.DefaultRequestHeaders.Authorization;
            client.DefaultRequestHeaders.Authorization = null;
            var values = new { sitePages = 80, siteDepth = 0, openWebPages = 45 };
            Ensure.Must((await client.PutAsJsonAsync(path, values, token)).StatusCode).Be(HttpStatusCode.Unauthorized);
            Ensure.Must((await client.DeleteAsync(path, token)).StatusCode).Be(HttpStatusCode.Unauthorized);
            client.DefaultRequestHeaders.Authorization = auth;
            var open = await Limits(client, new { seed = "http://127.0.0.1/open", allowExternal = true, nextVisit = later });
            Ensure.Must(open.Limits.GetProperty("maximumPages").GetInt32()).Be(400);
            Ensure.Must(open.Limits.GetProperty("maximumDepth").ValueKind).Be(System.Text.Json.JsonValueKind.Null);
            id = open.Id;
            var site = await Limits(client, new { seed = "http://127.0.0.1/site", nextVisit = later });
            Ensure.Must(site.Limits.GetProperty("maximumPages").GetInt32()).Be(100);
            Ensure.Must(site.Limits.GetProperty("maximumDepth").GetInt32()).Be(3);
            foreach (int pages in new[] { 0, 501 })
                Ensure.Must((await client.PostAsJsonAsync("crawl", new { seed = "http://127.0.0.1/x", allowExternal = true, maximumPages = pages }, token)).StatusCode)
                    .Be(HttpStatusCode.BadRequest);
            Ensure.Must((await client.PostAsJsonAsync("crawl/preview", new { seed = "http://127.0.0.1/", sample = "https://other.test/", allowExternal = true }, token)).StatusCode)
                .Be(HttpStatusCode.OK);
            Ensure.Must((await client.PutAsJsonAsync(path, values, token)).StatusCode).Be(HttpStatusCode.OK);
            foreach (var invalid in new[] { values with { sitePages = 0 }, values with { siteDepth = 21 }, values with { openWebPages = 501 } })
                Ensure.Must((await client.PutAsJsonAsync(path, invalid, token)).StatusCode).Be(HttpStatusCode.BadRequest);
            await app.StopAsync(token);
        }

        // A lower maximum applies to new jobs only, and does not block schedule edits.
        await using var restarted = Build(50, 60);
        using var second = await Connect(restarted);
        var edit = await second.PutAsJsonAsync($"crawl/{id}/schedule", new { maximumPages = 400, intervalHours = 24, nextVisit = later }, token);
        Ensure.Must(edit.StatusCode).Be(HttpStatusCode.NoContent);
        var stored = await second.GetFromJsonAsync<System.Text.Json.JsonElement>("crawl/" + id, token);
        Ensure.Must(stored.GetProperty("definition").GetProperty("limits").GetProperty("maximumPages").GetInt32()).Be(400);
        var capped = await Limits(second, new { seed = "http://127.0.0.1/capped", nextVisit = later });
        Ensure.Must(capped.Limits.GetProperty("maximumPages").GetInt32()).Be(60);
        Ensure.Must(capped.Limits.GetProperty("maximumDepth").GetInt32()).Be(0);
        var external = await Limits(second, new { seed = "http://127.0.0.1/web", allowExternal = true, nextVisit = later });
        Ensure.Must(external.Limits.GetProperty("maximumPages").GetInt32()).Be(45);
        Ensure.Must((await second.DeleteAsync("configuration/defaults", token)).StatusCode).Be(HttpStatusCode.OK);
        var reset = await Limits(second, new { seed = "http://127.0.0.1/reset", allowExternal = true, nextVisit = later });
        Ensure.Must(reset.Limits.GetProperty("maximumPages").GetInt32()).Be(50);
        await restarted.StopAsync(token);

        Microsoft.AspNetCore.Builder.WebApplication Build(int budget, int maximum) => Program.BuildApplication([
            "--urls", "http://127.0.0.1:0", "--Browser:AdminToken", key,
            "--Database:Path", Path.GetRelativePath(Environment.CurrentDirectory, Path.Combine(directory.Path, "app.db")),
            "--Indexing:Path", Path.Combine(directory.Path, "index"),
            "--Crawling:AllowedInternalHosts:0", "127.0.0.1",
            "--Crawling:OpenWebPageBudget", budget.ToString(), "--Crawling:MaximumPageBudget", maximum.ToString()]);

        async Task<HttpClient> Connect(Microsoft.AspNetCore.Builder.WebApplication app)
        {
            await app.StartAsync(token);
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.RequireSingle();
            var client = new HttpClient { BaseAddress = new Uri(address + "/api/") };
            client.DefaultRequestHeaders.Authorization = new("Bearer", key);
            return client;
        }

        async Task<(string Id, System.Text.Json.JsonElement Limits)> Limits(HttpClient client, object input)
        {
            var response = await client.PostAsJsonAsync("crawl", input, token);
            Ensure.Must(response.StatusCode).Be(HttpStatusCode.Accepted);
            var job = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(token);
            return (job.GetProperty("id").GetString()!, job.GetProperty("definition").GetProperty("limits"));
        }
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
        Ensure.Must(fallback).BeFalse();
        Ensure.Must(handler.Form).Contain("engines=" + expected + "&");
        Ensure.Must(handler.Form).NotContain("categories=");
        Ensure.Must(handler.Form).NotContain("private-id");
        Ensure.Must(handler.Form).Contain("safesearch=2");
        var hit = (result.Results).RequireSingle();
        Ensure.Must(hit.Source).Be("Google");
        if (type == SearchType.Web) Ensure.Must((hit).RequireType<WebHit>().Snippet).NotContain("<");
        if (type == SearchType.Images) Ensure.Must((hit).RequireType<ImageHit>().Src).Be("https://example.org/a.jpg");
        if (type == SearchType.Videos) (hit).RequireType<VideoHit>();
    }

    [Fact]
    public async Task DuckDuckGoUsesTheConfiguredIdentifier()
    {
        var handler = new Gateway { DuckDuckGo = true };
        using var provider = Create(handler);
        var result = await provider.WebAsync("DuckDuckGo", new("bread"), CancellationToken.None);
        Ensure.Must(handler.Form).Contain("engines=duckduckgo&");
        Ensure.Must((result!.Results).RequireSingle().Source).Be("DuckDuckGo");
    }

    [Fact]
    public async Task BlendingFusesDuplicateUrlsWithoutChangingLocalResults()
    {
        var handler = new Gateway();
        using var provider = Create(handler);
        var router = new SearchRouter(new Local(), provider, new UrlNormalizer());
        var request = new SearchRequest("oven");
        var (local, _) = await router.RouteAsync(request, SearchMode.Local, "Google", CancellationToken.None);
        Ensure.Must(handler.Requests).Be(0);
        var (blended, fallback) = await router.RouteAsync(request, SearchMode.Blended, "Google", CancellationToken.None);
        Ensure.Must(fallback).BeFalse();
        Ensure.Must((blended.Results).RequireSingle().Source).Be("local");
        Ensure.Must(blended.Results[0].Score).Be(2d / 61);
        Ensure.Must(local.Results[0].Score).Be(5);
        Ensure.Must((object?)(await provider.WebAsync("DuckDuckGo", request, CancellationToken.None))).BeNull();
        Ensure.Must((object?)(await provider.WebAsync("Google", new("!bing example"), CancellationToken.None))).BeNull();
        Ensure.Must(handler.Requests).Be(2);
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
            Ensure.Must(fallback).BeTrue();
            Ensure.Must((result.Results).RequireSingle().Source).Be("local");
        }
        Ensure.Must(handler.Requests).Be(4);
        Ensure.Must(provider.Health("Google")).Be("Cooling down");
        await Ensure.ThrowsAsync<OperationCanceledException>(() =>
            provider.WebAsync("Google", new("oven"), new CancellationToken(true)));
    }

    [Fact]
    public async Task SaturationFallsBackImmediatelyAndTimeoutReleasesSlot()
    {
        var handler = new Gateway { Stall = true };
        // The second call must run while the first still holds the slot, even on a busy machine.
        using var provider = Create(handler, timeoutMs: 1000);
        var first = provider.WebAsync("Google", new("oven"), CancellationToken.None);
        Ensure.Must((object?)(await provider.WebAsync("Google", new("oven"), CancellationToken.None))).BeNull();
        Ensure.Must((object?)(await first)).BeNull();
        handler.Stall = false;
        Ensure.Must((object?)(await provider.WebAsync("Google", new("oven"), CancellationToken.None))).NotBeNull();
        Ensure.Must(handler.Requests).Be(3);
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
