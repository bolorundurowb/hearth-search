using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using HearthSearch.Api;
using HearthSearch.Core.Configuration;
using HearthSearch.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using OmniAssert;
using Xunit;

namespace HearthSearch.IntegrationTests;

public sealed class SearchAnalyticsTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("hearth-analytics-").FullName;
    private readonly ManualClock clock = new();
    private string DatabasePath => Path.Combine(directory, "hearth.db");

    private SearchAnalytics Create(int retention = 30, bool enabled = true) => new(
        new DatabaseOptions { Path = DatabasePath },
        new BrowserOptions { SearchAnalytics = enabled, AnalyticsRetentionDays = retention }, clock);

    [Fact]
    public async Task TotalsAccumulateByDayAndSurviveRestart()
    {
        var token = TestContext.Current.CancellationToken;
        SchemaMigrator.Migrate(DatabasePath, token);
        await using (var first = Create())
        {
            for (int i = 0; i < 18; i++) first.RecordSearch(20, empty: false);
            first.RecordSearch(200, empty: true);
            first.RecordSearch(20_000, empty: true);
            first.RecordClick(top: true);
            await first.FlushAsync(token);
            first.RecordSearch(25, empty: false);
            await first.FlushAsync(token);
        }

        clock.Now = clock.Now.AddDays(1);
        await using var second = Create();
        second.RecordSearch(5, empty: false);
        second.RecordClick(top: false);
        var week = await second.ReadAsync(7, token);
        Ensure.Must(week.Days.Select(day => day.Day!.Value)).BeSequenceEqual([new DateOnly(2027, 1, 2), new DateOnly(2027, 1, 1)]);
        Ensure.Must(week.Total.Searches).Be(22L);
        Ensure.Must(week.Total.ZeroResults).Be(2L);
        Ensure.Must(week.Total.TopClicks).Be(1L);
        Ensure.Must(week.Total.OtherClicks).Be(1L);
        Ensure.Must(week.Days[1].AverageMs).Be((18 * 20 + 200 + 20_000 + 25) / 21d);
        Ensure.Must(week.Days[1].MedianUpToMs).Be(25);
        Ensure.Must(week.Days[1].SlowestUpToMs).Be(250);
        var today = await second.ReadAsync(1, token);
        Ensure.Must(today.Total.Searches).Be(1L);
        second.RecordSearch(20_000, empty: false);
        Ensure.Must((await second.ReadAsync(1, token)).Total.SlowestUpToMs).Be((int?)null);
    }

    [Fact]
    public async Task ExpiryContinuesAfterCollectionIsTurnedOff()
    {
        var token = TestContext.Current.CancellationToken;
        SchemaMigrator.Migrate(DatabasePath, token);
        await using (var active = Create(retention: 2))
        {
            active.RecordSearch(5, empty: false);
            await active.FlushAsync(token);
            clock.Now = clock.Now.AddDays(1);
            Ensure.Must((await active.ReadAsync(365, token)).Total.Searches).Be(1L);
        }

        await using var off = Create(retention: 2, enabled: false);
        off.RecordSearch(5, empty: false);
        off.RecordClick(top: true);
        Ensure.Must((await off.ReadAsync(365, token)).Total.Searches).Be(1L);
        clock.Now = clock.Now.AddDays(1);
        await off.FlushAsync(token);
        Ensure.Must(Count()).Be(0L);
    }

    [Fact]
    public async Task FailedSavesKeepTotalsWithoutCountingThemTwice()
    {
        var token = TestContext.Current.CancellationToken;
        await using var analytics = Create();
        analytics.RecordSearch(5, empty: false);
        await Ensure.ThrowsAsync<Turso.Data.Sqlite.SqliteException>(() => analytics.FlushAsync(token));
        analytics.RecordSearch(5, empty: true);
        SchemaMigrator.Migrate(DatabasePath, token);
        await analytics.FlushAsync(token);
        await analytics.FlushAsync(token);
        Ensure.Must((await analytics.ReadAsync(7, token)).Total.Searches).Be(2L);
    }

    [Fact]
    public async Task DeletionRemovesSavedAndPendingTotals()
    {
        var token = TestContext.Current.CancellationToken;
        SchemaMigrator.Migrate(DatabasePath, token);
        await using var analytics = Create();
        analytics.RecordSearch(5, empty: false);
        await analytics.FlushAsync(token);
        analytics.RecordSearch(5, empty: false);
        await analytics.DeleteAsync(token);
        Ensure.Must((await analytics.ReadAsync(7, token)).Days).BeEmpty();
        Ensure.Must(Count()).Be(0L);
    }

    [Fact]
    public async Task ConcurrentRecordingHasFixedMemoryAndStorage()
    {
        var token = TestContext.Current.CancellationToken;
        SchemaMigrator.Migrate(DatabasePath, token);
        await using var analytics = Create();
        analytics.RecordSearch(1, empty: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++) analytics.RecordSearch(i, empty: i % 2 == 0);
        Ensure.Must(GC.GetAllocatedBytesForCurrentThread() - before).Be(0L);
        Parallel.For(0, 20_000, i => analytics.RecordSearch(i, empty: false));
        await analytics.FlushAsync(token);
        Ensure.Must((await analytics.ReadAsync(1, token)).Total.Searches).Be(30_001L);
        Ensure.Must(Count() <= 15).BeTrue();
    }

    [Fact]
    public async Task ApiCountsSearchesOnceWithoutStoringTheirContent()
    {
        var token = TestContext.Current.CancellationToken;
        var key = Guid.NewGuid().ToString("N");
        const string secret = "zyxprivatewords";
        await using (var app = Build(enabled: true))
        {
            using var client = await Connect(app);
            Ensure.Must((await client.GetAsync("analytics", token)).StatusCode).Be(HttpStatusCode.Unauthorized);
            Ensure.Must((await client.DeleteAsync("analytics", token)).StatusCode).Be(HttpStatusCode.Unauthorized);
            foreach (var query in new[] { "", "&page=2", "&page=0", "&type=images" })
                await client.GetAsync("search?q=" + secret + query, token);
            Ensure.Must((await client.PostAsJsonAsync("click", new { rank = 2 }, token)).StatusCode).Be(HttpStatusCode.NoContent);
            Ensure.Must((await client.PostAsJsonAsync("click", new { rank = 0 }, token)).StatusCode).Be(HttpStatusCode.BadRequest);
            client.DefaultRequestHeaders.Authorization = new("Bearer", key);
            foreach (var days in new[] { "0", "366", "x" })
                Ensure.Must((await client.GetAsync("analytics?days=" + days, token)).StatusCode).Be(HttpStatusCode.BadRequest);
            // Stopping the service saves the totals that no request has read yet.
            await app.StopAsync(token);
        }

        foreach (var file in Directory.GetFiles(directory))
            Ensure.Must(Encoding.UTF8.GetString(await File.ReadAllBytesAsync(file, token)).Contains(secret)).BeFalse();

        await using var disabled = Build(enabled: false);
        using var second = await Connect(disabled);
        second.DefaultRequestHeaders.Authorization = new("Bearer", key);
        await second.GetAsync("search?q=" + secret, token);
        var response = await second.GetAsync("analytics?days=1", token);
        Ensure.Must(response.Headers.CacheControl!.NoStore).BeTrue();
        var report = await response.Content.ReadFromJsonAsync<JsonElement>(token);
        Ensure.Must(report.GetProperty("enabled").GetBoolean()).BeFalse();
        Ensure.Must(report.GetProperty("total").GetProperty("searches").GetInt64()).Be(2L);
        Ensure.Must(report.GetProperty("total").GetProperty("zeroResults").GetInt64()).Be(2L);
        Ensure.Must(report.GetProperty("total").GetProperty("topClicks").GetInt64()).Be(1L);
        Ensure.Must((await second.DeleteAsync("analytics", token)).StatusCode).Be(HttpStatusCode.NoContent);
        Ensure.Must((await second.GetFromJsonAsync<JsonElement>("analytics", token)).GetProperty("days").GetArrayLength()).Be(0);
        await disabled.StopAsync(token);

        WebApplication Build(bool enabled) => Program.BuildApplication([
            "--urls", "http://127.0.0.1:0", "--Browser:AdminToken", key, "--Browser:ClickMetrics", "true",
            "--Browser:SearchAnalytics", enabled.ToString(), "--Database:Path", DatabasePath,
            "--Indexing:Path", Path.Combine(directory, "index")]);

        async Task<HttpClient> Connect(WebApplication app)
        {
            await app.StartAsync(token);
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.RequireSingle();
            return new HttpClient { BaseAddress = new Uri(address + "/api/") };
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(365, true)]
    [InlineData(366, false)]
    public void RetentionIsValidated(int days, bool valid) =>
        Ensure.Must(!new BrowserOptions { AnalyticsRetentionDays = days }.Validate().Any()).Be(valid);

    private long Count()
    {
        using var connection = DatabaseConnection.Open(DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM search_analytics";
        return Convert.ToInt64(command.ExecuteScalar());
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now = new(2027, 1, 1, 23, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
