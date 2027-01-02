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
using OmniAssert;

namespace HearthSearch.IntegrationTests;

/// <summary>Checks the published JSON and query behaviour over HTTP, using stored documents.</summary>
public sealed class HttpContractTests : IAsyncLifetime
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
        Ensure.Must(response.GetProperty("results").EnumerateArray()
            .Select(hit => hit.GetProperty("url").GetString()!).Order()).BeSequenceEqual(expected.Order());
    }

    [Fact]
    public async Task EachSearchTypeKeepsItsDocumentedFields()
    {
        var web = await GetAsync("/api/search?q=seasoned");
        Ensure.Must(Names(web)).BeSequenceEqual(["cached", "didYouMean", "generation", "hasMore", "page", "perPage", "query", "results",
            "tookMs", "total", "totalIsCapped", "type"]);
        var page = (web.GetProperty("results").EnumerateArray()).RequireSingle();
        Ensure.Must(Names(page)).BeSequenceEqual(["displayUrl", "favicon", "score", "snippet", "source", "title", "url"]);
        Ensure.Must(page.GetProperty("snippet").GetString()).Contain("&lt;script&gt;");
        Ensure.Must(page.GetProperty("snippet").GetString()).Contain("<mark>");

        var image = ((await GetAsync("/api/search?q=clay&type=images")).GetProperty("results").EnumerateArray()).RequireSingle();
        Ensure.Must(Names(image)).BeSequenceEqual(["alt", "height", "pageUrl", "score", "source", "src", "thumbnail", "width"]);
        Ensure.Must(image.GetProperty("pageUrl").GetString()).Be(Guide);
        Ensure.Must(image.GetProperty("width").GetInt32()).Be(640);

        var video = ((await GetAsync("/api/search?q=lighting&type=videos")).GetProperty("results").EnumerateArray()).RequireSingle();
        Ensure.Must(Names(video)).BeSequenceEqual(["duration", "kind", "pageUrl", "score", "source", "src", "thumbnail", "title"]);
    }

    [Fact]
    public async Task SuggestionsAreAnArrayOfStrings()
    {
        var suggestions = await GetAsync("/api/autocomplete?q=bread");
        Ensure.Must(suggestions.EnumerateArray().Select(item => item.GetString())).Contain("Bread oven guide");
    }

    [Fact]
    public async Task SettingsExposeTheInstanceSafeSearchDefault()
    {
        var settings = await GetAsync("/api/settings");
        Ensure.Must(settings.GetProperty("defaultSafeSearch").GetBoolean()).BeTrue();
    }

    [Fact]
    public async Task InvalidRequestsAndIndexStatusHaveStableResponses()
    {
        string tooLong = new('a', 257);
        foreach (string path in new[] { "search", "search?q=", "search?q=%20", "search?q=" + tooLong,
            "autocomplete?q=" + tooLong, "autocomplete" })
            Ensure.Must((await client.GetAsync("/api/" + path, Token)).StatusCode).Be(HttpStatusCode.BadRequest);
        Ensure.Must((await client.GetAsync("/api/unknown", Token)).StatusCode).Be(HttpStatusCode.NotFound);

        var status = await GetAsync("/api/index/status");
        Ensure.Must(Names(status)).BeSequenceEqual(["active", "analyzer", "checkpoint", "failures", "generation", "pending", "rebuilding",
            "scanned", "schema", "stale"]);
        Ensure.Must(status.GetProperty("failures").GetInt64()).Be(0);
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
