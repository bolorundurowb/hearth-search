using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HearthSearch.Api;
using HearthSearch.Core.Persistence;
using HearthSearch.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HearthSearch.IntegrationTests;

/// <summary>Checks the published JSON and query behaviour over HTTP, using stored documents.</summary>
public sealed class HttpCompatibilityTests : IAsyncLifetime
{
    private const string Guide = "https://docs.example.org/oven";
    private const string Manual = "https://example.org/manual.pdf";
    private const string Other = "https://example.net/stove";

    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("hearth-http-");
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
    private WebApplication? app;
    private HttpClient client = new();

    private CancellationToken Token => timeout.Token;

    public async ValueTask InitializeAsync()
    {
        string path = Path.Combine(directory.FullName, "hearth.db");
        SchemaMigrator.Migrate(path, Token);
        Store(path, "guide", Guide, "Bread oven guide", "Seasoned oak <script>alert(1)</script> warms the bread oven.");
        Store(path, "manual", Manual, "Oven manual", "Sweep the chimney of a bread oven.");
        Store(path, "other", Other, "Stove notes", "An oven for bread and a stove for soup.");
        using (var connection = DatabaseConnection.Open(path))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO media (document_id, kind, url, alt_text, title, width, height) VALUES
                    ('guide', 'image', 'https://docs.example.org/oven.png', 'Clay oven', '', 640, 480),
                    ('guide', 'video', 'https://docs.example.org/oven.mp4', '', 'Lighting the oven', 0, 0)
                """;
            command.ExecuteNonQuery();
        }

        app = Program.BuildApplication(["--urls", "http://127.0.0.1:0", "--Database:Path", path,
            "--Indexing:Path", Path.Combine(directory.FullName, "index")]);
        await app.StartAsync(Token);
        client.BaseAddress = new Uri(app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        while ((await GetAsync("/api/search?q=oven")).GetProperty("total").GetInt32() != 3)
            await Task.Delay(50, Token);
    }

    [Theory]
    [InlineData("oven", Guide, Manual, Other)]
    [InlineData("\"bread oven\"", Guide, Manual)]
    [InlineData("oven -chimney", Guide, Other)]
    [InlineData("oven site:example.org", Guide, Manual)]
    [InlineData("oven -site:example.org", Other)]
    [InlineData("oven filetype:pdf", Manual)]
    [InlineData("oven -filetype:pdf site:example.org", Guide)]
    public async Task OperatorsSelectTheExpectedPages(string query, params string[] expected)
    {
        var response = await GetAsync("/api/search?q=" + Uri.EscapeDataString(query));
        Assert.Equal(expected.Order(), response.GetProperty("results").EnumerateArray()
            .Select(hit => hit.GetProperty("url").GetString()!).Order());
    }

    [Fact]
    public async Task EachSearchTypeKeepsItsDocumentedFields()
    {
        var web = await GetAsync("/api/search?q=seasoned");
        Assert.Equal(["cached", "didYouMean", "generation", "hasMore", "page", "perPage", "query", "results",
            "tookMs", "total", "totalIsCapped", "type"], Names(web));
        var page = Assert.Single(web.GetProperty("results").EnumerateArray());
        Assert.Equal(["displayUrl", "favicon", "score", "snippet", "source", "title", "url"], Names(page));
        Assert.Contains("&lt;script&gt;", page.GetProperty("snippet").GetString());
        Assert.Contains("<mark>", page.GetProperty("snippet").GetString());

        var image = Assert.Single((await GetAsync("/api/search?q=clay&type=images")).GetProperty("results").EnumerateArray());
        Assert.Equal(["alt", "height", "pageUrl", "score", "source", "src", "thumbnail", "width"], Names(image));
        Assert.Equal(Guide, image.GetProperty("pageUrl").GetString());
        Assert.Equal(640, image.GetProperty("width").GetInt32());

        var video = Assert.Single((await GetAsync("/api/search?q=lighting&type=videos")).GetProperty("results").EnumerateArray());
        Assert.Equal(["duration", "kind", "pageUrl", "score", "source", "src", "thumbnail", "title"], Names(video));
    }

    [Fact]
    public async Task SuggestionsKeepBothResponseShapes()
    {
        var current = await GetAsync("/api/autocomplete?q=bread");
        var legacy = await GetAsync("/api/suggest?q=bread");
        Assert.Contains("Bread oven guide", current.EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(["suggestions"], Names(legacy));
        Assert.Equal(current.GetRawText(), legacy.GetProperty("suggestions").GetRawText());
    }

    [Fact]
    public async Task InvalidRequestsAndIndexStatusHaveStableResponses()
    {
        string tooLong = new('a', 257);
        foreach (string path in new[] { "search", "search?q=", "search?q=%20", "search?q=" + tooLong,
            "autocomplete?q=" + tooLong, "suggest?q=" + tooLong, "suggest" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/" + path, Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/unknown", Token)).StatusCode);

        var status = await GetAsync("/api/index/status");
        Assert.Equal(["active", "analyzer", "checkpoint", "failures", "generation", "pending", "rebuilding",
            "scanned", "schema", "stale"], Names(status));
        Assert.Equal(0, status.GetProperty("failures").GetInt64());
    }

    public async ValueTask DisposeAsync()
    {
        client.Dispose();
        if (app is not null)
        {
            await app.StopAsync(CancellationToken.None);
            await app.DisposeAsync();
        }
        timeout.Dispose();
        directory.Delete(recursive: true);
    }

    private Task<JsonElement> GetAsync(string path) => client.GetFromJsonAsync<JsonElement>(path, Token);

    private static string[] Names(JsonElement element) =>
        element.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray();

    private void Store(string path, string id, string url, string title, string body) =>
        new DocumentStorage(path).Upsert(
            new StoredDocument(id, url, new Uri(url).Host, title, body, "hash-" + id, 1, 1, 1), Token);
}
