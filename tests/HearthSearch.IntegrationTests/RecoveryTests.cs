using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Crawling;
using HearthSearch.Core.Persistence;
using HearthSearch.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using OmniAssert;

namespace HearthSearch.IntegrationTests;

/// <summary>Interrupts the complete application and checks that accepted work survives.</summary>
public sealed class RecoveryTests : IAsyncLifetime
{
    private const int PageCount = 40;

    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("hearth-recovery-");
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
    private readonly ConcurrentDictionary<int, TaskCompletionSource> held = new();
    private readonly WebApplication site;

    private CancellationToken Token => timeout.Token;
    private string DatabasePath => Path.Combine(directory.FullName, "hearth.db");
    private string IndexPath => Path.Combine(directory.FullName, "index");

    private string[] Arguments =>
    [
        "--urls", "http://127.0.0.1:0", "--Database:Path", DatabasePath, "--Indexing:Path", IndexPath,
        "--Crawling:AllowedInternalHosts:0", "127.0.0.1", "--Crawling:PerHostMinimumDelay", "00:00:00.010",
        "--Crawling:LeaseDuration", "00:00:02"
    ];

    public RecoveryTests()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        site = builder.Build();
        site.MapGet("/page/{number:int}", async (int number, HttpContext context) =>
        {
            if (held.TryGetValue(number, out var requested))
            {
                requested.TrySetResult();
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
            }
            string links = string.Concat(new[] { number * 2, number * 2 + 1 }.Where(next => next <= PageCount)
                .Select(next => $"<a href='/page/{next}'>next</a>"));
            return Results.Content($"<!doctype html><title>Page {number}</title><p>hearth number{number}</p>{links}", "text/html");
        });
    }

    public async ValueTask InitializeAsync() => await site.StartAsync(Token);

    [Fact]
    public async Task KilledProcessesLoseNoAcceptedPages()
    {
        SchemaMigrator.Migrate(DatabasePath, Token);
        await CreateJobAsync();

        // A held page guarantees that the process owns a lease at the moment it is killed.
        foreach (int number in new[] { 5, 23 })
        {
            var requested = held[number] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using var process = StartProcess();
            try
            {
                await requested.Task.WaitAsync(Token);
            }
            finally
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
            Ensure.Must(Scalar("SELECT COUNT(*) FROM crawl_frontier WHERE status = 'leased'")).BeInRange(1, 16);
            held.Clear();
        }

        await using var app = Api.Program.BuildApplication(Arguments);
        await app.StartAsync(Token);
        await WaitForTotalAsync(app, PageCount);
        await app.StopAsync(Token);

        Ensure.Must(Scalar("SELECT COUNT(*) FROM documents")).Be(PageCount);
        Ensure.Must(Scalar("SELECT accepted_urls FROM crawl_jobs")).Be(PageCount);
        Ensure.Must(Scalar("SELECT COUNT(*) FROM crawl_frontier WHERE status = 'pending'")).Be(PageCount);
        AssertEveryVersionHasAnEvent();
    }

    [Fact]
    public async Task GracefulShutdownReturnsLeasesAndReportsNoErrors()
    {
        SchemaMigrator.Migrate(DatabasePath, Token);
        await CreateJobAsync();
        var requested = held[9] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var errors = new ErrorLog();

        await using (var app = Api.Program.BuildApplication(Arguments))
        {
            app.Services.GetRequiredService<ILoggerFactory>().AddProvider(errors);
            await app.StartAsync(Token);
            await requested.Task.WaitAsync(Token);
            var timer = Stopwatch.StartNew();
            await app.StopAsync(Token);
            Ensure.Must(timer.Elapsed < TimeSpan.FromSeconds(10)).BeTrue();
        }

        Ensure.Must(errors.Messages).BeEmpty();
        Ensure.Must(Scalar("SELECT COUNT(*) FROM crawl_frontier WHERE status IN ('leased', 'failed')")).Be(0);
        // An interrupted fetch must not count towards the attempt limit.
        Ensure.Must(Scalar("SELECT COALESCE(MAX(attempt_count), 0) FROM crawl_frontier")).Be(0);
        AssertEveryVersionHasAnEvent();
    }

    [Fact]
    public async Task RestoredBackupReplacesLaterDataAndRebuildsTheIndex()
    {
        string backup = Path.Combine(directory.FullName, "backup");
        SchemaMigrator.Migrate(DatabasePath, Token);
        Store("before");
        await RunUntilTotalAsync(1);
        Directory.CreateDirectory(backup);
        foreach (string file in Directory.GetFiles(directory.FullName, "hearth.db*"))
            File.Copy(file, Path.Combine(backup, Path.GetFileName(file)));

        Store("after");
        await RunUntilTotalAsync(2);

        foreach (string file in Directory.GetFiles(directory.FullName, "hearth.db*"))
            File.Delete(file);
        Directory.Delete(IndexPath, recursive: true);
        foreach (string file in Directory.GetFiles(backup))
            File.Copy(file, Path.Combine(directory.FullName, Path.GetFileName(file)));

        string url = await RunUntilTotalAsync(1);
        Ensure.Must(url).Be("https://example.org/before");
        Ensure.Must(Scalar("SELECT COUNT(*) FROM documents")).Be(1);
    }

    [Fact]
    public async Task SaturatedQueueLetsWaitingCallersCancelWithoutRunningTheirWork()
    {
        await using var queue = new DatabaseWorkerQueue(concurrency: 1, capacity: 2);
        using var release = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int ran = 0;
        var running = queue.ExecuteAsync(() =>
        {
            started.SetResult();
            release.Wait(Token);
            return 1;
        }, Token);
        await started.Task.WaitAsync(Token);

        try
        {
            var waiting = Enumerable.Range(0, 20)
                .Select(_ => queue.ExecuteAsync(() => Interlocked.Increment(ref ran), cancel.Token)).ToArray();
            await cancel.CancelAsync();
            foreach (var task in waiting)
                await Ensure.ThrowsAsync<OperationCanceledException>(() => task.WaitAsync(Token));
        }
        finally
        {
            release.Set();
        }

        Ensure.Must(await running).Be(1);
        Ensure.Must(await queue.ExecuteAsync(() => 2, Token)).Be(2);
        Ensure.Must(ran).Be(0);
    }

    public async ValueTask DisposeAsync()
    {
        await site.DisposeAsync();
        timeout.Dispose();
        directory.Delete(recursive: true);
    }

    private async Task CreateJobAsync()
    {
        string address = site.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        await using var frontier = new AsyncCrawlFrontier(new DatabaseOptions { Path = DatabasePath }, new CrawlingOptions(), TimeProvider.System);
        await frontier.CreateJobAsync("job", new CrawlJobDefinition([new Uri(address + "/page/1")],
            CrawlScope.SeedHosts, new CrawlLimits(1000, 20)), Token);
    }

    private Process StartProcess()
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(typeof(Api.Program).Assembly.Location);
        foreach (string argument in Arguments.Concat(["--Logging:LogLevel:Default", "Error"]))
            start.ArgumentList.Add(argument);
        return Process.Start(start)!;
    }

    private async Task<string> RunUntilTotalAsync(int expected)
    {
        await using var app = Api.Program.BuildApplication(Arguments);
        await app.StartAsync(Token);
        string url = await WaitForTotalAsync(app, expected);
        await app.StopAsync(Token);
        return url;
    }

    private async Task<string> WaitForTotalAsync(WebApplication app, int expected)
    {
        string address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        while (true)
        {
            var response = await client.GetFromJsonAsync<JsonElement>("/api/search?q=hearth", Token);
            if (response.GetProperty("total").GetInt32() == expected)
                return response.GetProperty("results")[0].GetProperty("url").GetString()!;
            await Task.Delay(50, Token);
        }
    }

    private void Store(string id) => new DocumentStorage(DatabasePath).Upsert(
        new StoredDocument(id, "https://example.org/" + id, "example.org", id, "hearth", "hash-" + id, 1, 1, 1), Token);

    private void AssertEveryVersionHasAnEvent() => Ensure.Must(Scalar("""
        SELECT COUNT(*) FROM documents d WHERE NOT EXISTS (
            SELECT 1 FROM index_changes c WHERE c.document_id = d.id AND c.document_version = d.version)
        """)).Be(0);

    private long Scalar(string sql)
    {
        using var connection = DatabaseConnection.Open(DatabasePath);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private sealed class ErrorLog : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                Messages.Enqueue($"{formatter(state, exception)} {exception}");
        }

        public void Dispose() { }
    }
}
