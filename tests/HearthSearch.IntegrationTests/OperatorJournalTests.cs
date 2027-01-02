using System.Net;
using System.Net.Http.Json;
using HearthSearch.Api;
using HearthSearch.Core.Configuration;
using HearthSearch.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using OmniAssert;
using Xunit;

namespace HearthSearch.IntegrationTests;

public sealed class OperatorJournalTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("hearth-journal-").FullName;
    private string PathName => Path.Combine(directory, "test.db");
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task AlertsSurviveRestartAndOnlyRecoverWhenTheConditionClears()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new Clock();
        var database = new DatabaseOptions { Path = PathName };
        var options = new BrowserOptions { AuditRetentionDays = 1, IndexLagThreshold = 1, CrawlFailureThreshold = 2 };
        SchemaMigrator.Migrate(PathName, token);
        using (var connection = DatabaseConnection.Open(PathName))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"""
                INSERT INTO crawl_failures(job_id, host, reason, occurred) VALUES
                ('a','example.org',1,{clock.Now.ToUnixTimeMilliseconds()}),
                ('b','example.org',1,{clock.Now.ToUnixTimeMilliseconds()})
                """;
            command.ExecuteNonQuery();
            command.CommandText = "INSERT INTO index_changes(document_id,document_version,operation) VALUES ('x',1,'delete')";
            command.ExecuteNonQuery();
        }
        string id;
        await using (var journal = new OperatorJournal(database, options, clock))
        {
            var sample = await journal.SampleAsync(token);
            Ensure.Must(sample.Crawl && sample.Lag).BeTrue();
            var opened = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => journal.ObserveAsync("Crawl", true, token)));
            Ensure.Must(opened.Count(value => value)).Be(1);
            id = (await journal.ReadAsync(token)).Alerts.RequireSingle().Id;
            Ensure.Must(await journal.AcknowledgeAsync(id, token)).BeTrue();
            Ensure.Must(await journal.AcknowledgeAsync(id, token)).BeFalse();
            await journal.BeginAsync("Administrator token", "Start crawl", token);
        }
        await using var restarted = new OperatorJournal(database, options, clock);
        clock.Now = clock.Now.AddDays(2);
        await restarted.ExpireAsync(token);
        var report = await restarted.ReadAsync(token);
        Ensure.Must(report.Audit).BeEmpty();
        Ensure.Must(report.Alerts.RequireSingle().Acknowledged.HasValue).BeTrue();
        Ensure.Must((await restarted.SampleAsync(token)).Crawl).BeFalse();
        Ensure.Must(await restarted.ObserveAsync("Crawl", false, token)).BeTrue();
        Ensure.Must(await restarted.ObserveAsync("Crawl", false, token)).BeFalse();
        Ensure.Must((await restarted.ReadAsync(token)).Alerts.RequireSingle().Recovered.HasValue).BeTrue();
        Ensure.Must(await restarted.ObserveAsync("Crawl", true, token)).BeTrue();
        Ensure.Must(await restarted.AcknowledgeAsync(id, token)).BeFalse();
        clock.Now = clock.Now.AddDays(2);
        await restarted.ExpireAsync(token);
        Ensure.Must((await restarted.ReadAsync(token)).Alerts.RequireSingle().Acknowledged.HasValue).BeFalse();
    }

    [Fact]
    public async Task RepeatedRebuildFailuresOpenOneAlertAndSuccessfulRetryClosesIt()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        var root = Path.Combine(directory, "index");
        // Prevent activation without changing permissions on the test machine.
        var obstruction = Directory.CreateDirectory(Path.Combine(root, "CURRENT.tmp"));
        await using var app = Program.BuildApplication(["--urls", "http://127.0.0.1:0", "--Browser:RebuildFailureThreshold", "2",
            "--Database:Path", PathName, "--Indexing:Path", root]);
        await app.StartAsync(token);
        var journal = app.Services.GetRequiredService<OperatorJournal>();
        var worker = app.Services.GetRequiredService<IndexWorker>();
        while (worker.Status.Failures < 1) await Task.Delay(20, token);
        Ensure.Must((await journal.ReadAsync(token)).Alerts).BeEmpty();
        while (worker.Status.Failures < 3) await Task.Delay(20, token);
        var incident = (await journal.ReadAsync(token)).Alerts.RequireSingle();
        Ensure.Must(incident.Kind).Be("Rebuild");
        Ensure.Must(incident.Recovered.HasValue).BeFalse();
        obstruction.Delete();
        while (!(await journal.ReadAsync(token)).Alerts.RequireSingle().Recovered.HasValue)
            await Task.Delay(50, token);
        Ensure.Must((await journal.ReadAsync(token)).Alerts.RequireSingle().Id).Be(incident.Id);
        await app.StopAsync(token);
    }

    [Fact]
    public async Task OnlyAuthenticatedChangesReachTheRedactedAuditTrail()
    {
        var token = TestContext.Current.CancellationToken;
        string key = Guid.NewGuid().ToString("N");
        await using var app = Program.BuildApplication(["--urls", "http://127.0.0.1:0", "--Browser:AdminToken", key,
            "--Database:Path", PathName, "--Indexing:Path", Path.Combine(directory, "index")]);
        await app.StartAsync(token);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.RequireSingle();
        using var client = new HttpClient { BaseAddress = new Uri(address + "/api/") };
        Ensure.Must((await client.GetAsync("operations", token)).StatusCode).Be(HttpStatusCode.Unauthorized);
        Ensure.Must((await client.DeleteAsync("analytics", token)).StatusCode).Be(HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Authorization = new("Bearer", key);
        await client.PostAsJsonAsync("index", new { action = "refresh" }, token);
        await client.PostAsJsonAsync("index/remove", new { url = "https://private.example/", id = key, version = 0 }, token);
        await client.DeleteAsync("analytics", token);
        var journal = app.Services.GetRequiredService<OperatorJournal>();
        await journal.ObserveAsync("Crawl", true, token);
        string id = (await journal.ReadAsync(token)).Alerts.RequireSingle().Id;
        Ensure.Must((await client.PostAsync($"alerts/{id}/acknowledge", null, token)).StatusCode).Be(HttpStatusCode.NoContent);
        var result = await client.GetStringAsync("operations", token);
        Ensure.Must(result.Contains(key) || result.Contains("private.example")).BeFalse();
        var history = (await journal.ReadAsync(token)).Audit;
        Ensure.Must(history.Count).Be(4);
        Ensure.Must(history.All(entry => entry.Actor == "Administrator token" && entry.Occurred > 0)).BeTrue();
        Ensure.Must(history.Single(entry => entry.Action == "Refresh index").Outcome).Be("Accepted");
        Ensure.Must(history.Single(entry => entry.Action == "Remove page").Outcome).Be("Rejected");
        Ensure.Must(history.Single(entry => entry.Action == "Delete analytics").Outcome).Be("Succeeded");
        Ensure.Must(history.Single(entry => entry.Action == "Acknowledge alert").Outcome).Be("Succeeded");
        await app.StopAsync(token);
    }

    public void Dispose() => Directory.Delete(directory, true);
}
