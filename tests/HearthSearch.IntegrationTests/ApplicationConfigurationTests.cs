using HearthSearch.Api;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Diagnostics;
using HearthSearch.Core.Persistence;
using HearthSearch.Core.Search;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenTelemetry.Trace;
using Xunit;
using OmniAssert;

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

        Ensure.Must(database.Path).Be(Path.Combine(directory, "bound-test.db"));
        Ensure.Must(File.Exists(database.Path)).BeTrue();
        var storage = app.Services.GetRequiredService<IAsyncDocumentStorage>();
        Ensure.Must((object?)(await storage.FindByUrlAsync("https://example.org/", timeout.Token))).BeNull();
        var index = app.Services.GetRequiredService<LuceneSearcherSource>();
        Ensure.Must(ReferenceEquals(index, app.Services.GetRequiredService<LuceneSearcherSource>())).BeTrue();
        Ensure.Must(Directory.Exists(Path.Combine(directory, "index"))).BeTrue();
        var results = await app.Services.GetRequiredService<ISearchService>()
            .SearchAsync(new SearchRequest("hearth"), timeout.Token);
        Ensure.Must(results.Results).BeEmpty();
        Ensure.Must(search.CandidateCount).Be(500);
        Ensure.Must(search.PageSize).Be(25);
        Ensure.Must(telemetry.ServiceName).Be(new TelemetryOptions().ServiceName);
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

        var exception = await Ensure.ThrowsAsync<OptionsValidationException>(() => app.StartAsync(timeout.Token));

        Ensure.Must(exception.Exception.Message).Contain("Crawling:PerHostConcurrency");
    }

    [Fact]
    public async Task TelemetryRecordsHearthSearchActivities()
    {
        await using var app = Program.BuildApplication(["--Indexing:Path", Path.Combine(directory, "index"), "--urls", "http://127.0.0.1:0", "--Database:Path", Path.Combine(directory, "hearth.db")]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(timeout.Token);

        Ensure.Must((object?)(app.Services.GetService<TracerProvider>())).NotBeNull();

        using var activity = HearthSearchTelemetry.ActivitySource.StartActivity("integration-test");

        Ensure.Must((object?)(activity)).NotBeNull();
        Ensure.Must(activity.IsAllDataRequested).BeTrue();
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
