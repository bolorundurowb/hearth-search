using HearthSearch.Api;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Diagnostics;
using HearthSearch.Core.Persistence;
using HearthSearch.Core.Search;
using HearthSearch.Indexing.Lucene;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenTelemetry.Trace;
using Xunit;

namespace HearthSearch.IntegrationTests;

public sealed class ApplicationConfigurationTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("hearth-configuration-").FullName;

    [Fact]
    public async Task OptionsAreBoundFromConfiguration()
    {
        await using var app = Program.BuildApplication(
        [
            "--urls", "http://127.0.0.1:0",
            "--Database:Path", Path.Combine(directory, "bound-test.db"),
            "--Indexing:Path", Path.Combine(directory, "index"),
            "--Search:CandidateCount=500",
            "--Search:PageSize=25",
        ]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(timeout.Token);

        var database = app.Services.GetRequiredService<IOptions<DatabaseOptions>>().Value;
        var search = app.Services.GetRequiredService<IOptions<SearchOptions>>().Value;
        var telemetry = app.Services.GetRequiredService<IOptions<TelemetryOptions>>().Value;

        Assert.Equal(Path.Combine(directory, "bound-test.db"), database.Path);
        Assert.True(File.Exists(database.Path));
        var storage = app.Services.GetRequiredService<IAsyncDocumentStorage>();
        Assert.Null(await storage.FindByUrlAsync("https://example.org/", timeout.Token));
        var index = app.Services.GetRequiredService<LuceneIndex>();
        Assert.Same(index, app.Services.GetRequiredService<LuceneIndex>());
        Assert.True(Directory.Exists(Path.Combine(directory, "index")));
        var results = await app.Services.GetRequiredService<ISearchService>()
            .SearchAsync(new SearchRequest("hearth"), timeout.Token);
        Assert.Empty(results.Results);
        Assert.Equal(500, search.CandidateCount);
        Assert.Equal(25, search.PageSize);
        Assert.Equal(new TelemetryOptions().ServiceName, telemetry.ServiceName);
    }

    [Fact]
    public async Task InvalidOptionsPreventStartup()
    {
        await using var app = Program.BuildApplication(
        [
            "--urls", "http://127.0.0.1:0",
            "--Database:Path", Path.Combine(directory, "invalid.db"),
            "--Crawling:GlobalFetchConcurrency=4",
            "--Crawling:PerHostConcurrency=8",
        ]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var exception = await Assert.ThrowsAnyAsync<OptionsValidationException>(
            () => app.StartAsync(timeout.Token));

        Assert.Contains("Crawling:PerHostConcurrency", exception.Message);
    }

    [Fact]
    public async Task TelemetryRecordsHearthSearchActivities()
    {
        await using var app = Program.BuildApplication(["--Indexing:Path", Path.Combine(directory, "index"), "--urls", "http://127.0.0.1:0", "--Database:Path", Path.Combine(directory, "hearth.db")]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(timeout.Token);

        Assert.NotNull(app.Services.GetService<TracerProvider>());

        using var activity = HearthSearchTelemetry.ActivitySource.StartActivity("integration-test");

        Assert.NotNull(activity);
        Assert.True(activity.IsAllDataRequested);
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
