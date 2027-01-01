using HearthSearch.Api;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using HearthSearch.Crawling;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Crawling;
using HearthSearch.Infrastructure.Persistence;
using Xunit;

namespace HearthSearch.IntegrationTests;

public sealed class CrawlFrontierTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("hearth-frontier-").FullName;
    private readonly ManualTimeProvider time = new();
    private readonly CrawlingOptions crawling = new() { MaximumAttempts = 2 };
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public CrawlFrontierTests() => SchemaMigrator.Migrate(DatabasePath, Token);

    private string DatabasePath => Path.Combine(directory, "hearth.db");

    [Fact]
    public async Task JobAndLeasesSurviveRestartAndExpiredLeaseIsRecovered()
    {
        CrawlLease original;
        await using (var frontier = OpenFrontier())
        {
            await frontier.CreateJobAsync("job", Job("https://a.test/"), Token);
            original = Assert.Single(await frontier.LeaseAsync(10, Token));
        }

        await using var restarted = OpenFrontier();
        Assert.Empty(await restarted.LeaseAsync(10, Token));
        time.Advance(crawling.LeaseDuration);
        var recovered = Assert.Single(await restarted.LeaseAsync(10, Token));

        Assert.Equal(original.Url, recovered.Url);
        Assert.Equal(2, recovered.Attempt);
        Assert.False(await restarted.CompleteAsync(original, Token));
        Assert.Null(await restarted.RenewAsync(original, Token));
        Assert.True(await restarted.CompleteAsync(recovered, Token));
        await AssertJob(restarted, CrawlJobStatus.Completed, new CrawlStatistics(0, 0, 1, 0, 0));
    }

    [Fact]
    public async Task RenewedLeaseIsNotRecoveredAtItsOriginalExpiry()
    {
        await using var frontier = OpenFrontier();
        await frontier.CreateJobAsync("job", Job("https://a.test/"), Token);
        var lease = Assert.Single(await frontier.LeaseAsync(1, Token));
        time.Advance(crawling.LeaseDuration / 2);
        var renewed = await frontier.RenewAsync(lease, Token);
        time.Advance(crawling.LeaseDuration / 2);

        Assert.NotNull(renewed);
        Assert.Empty(await frontier.LeaseAsync(1, Token));
        Assert.True(await frontier.CompleteAsync(renewed, Token));
    }

    [Fact]
    public async Task RepeatedlyExpiredLeaseFailsTheUrlAndFinishesTheJob()
    {
        await using var frontier = OpenFrontier();
        await frontier.CreateJobAsync("job", Job("https://a.test/"), Token);
        for (int attempt = 0; attempt < crawling.MaximumAttempts; attempt++)
        {
            Assert.Single(await frontier.LeaseAsync(1, Token));
            time.Advance(crawling.LeaseDuration);
        }

        Assert.Empty(await frontier.LeaseAsync(1, Token));
        await AssertJob(frontier, CrawlJobStatus.Completed, new CrawlStatistics(0, 0, 0, 1, 0));
    }

    [Fact]
    public async Task LeasesRespectHostLimitPriorityAndRotation()
    {
        await using var frontier = OpenFrontier();
        await frontier.CreateJobAsync("job", Job("https://a.test/", "https://b.test/", "https://c.test/"), Token);
        await frontier.EnqueueAsync("job",
        [
            new FrontierEntry(new Uri("https://a.test/low"), 1, -1),
            new FrontierEntry(new Uri("https://a.test/high"), 1, 10),
        ], Token);

        var leases = new List<CrawlLease>();
        for (int i = 0; i < 3; i++)
            leases.Add(Assert.Single(await frontier.LeaseAsync(1, Token)));
        Assert.Equal(["https://a.test/high", "https://b.test/", "https://c.test/"],
            leases.Select(lease => lease.Url.AbsoluteUri));

        Assert.Equal("https://a.test/", Assert.Single(await frontier.LeaseAsync(10, Token)).Url.AbsoluteUri);
        Assert.Empty(await frontier.LeaseAsync(10, Token));
        Assert.True(await frontier.CompleteAsync(leases[0], Token));
        Assert.Equal("https://a.test/low", Assert.Single(await frontier.LeaseAsync(10, Token)).Url.AbsoluteUri);
    }

    [Fact]
    public async Task EntriesAreNotLeasedBeforeTheirDueTime()
    {
        await using var frontier = OpenFrontier();
        await frontier.CreateJobAsync("job", Job("https://a.test/"), Token);
        Assert.True(await frontier.CompleteAsync(await AddThenLeaseSeed(), Token));

        Assert.Empty(await frontier.LeaseAsync(1, Token));
        time.Advance(TimeSpan.FromHours(1));
        Assert.Equal("https://a.test/later", Assert.Single(await frontier.LeaseAsync(1, Token)).Url.AbsoluteUri);

        async Task<CrawlLease> AddThenLeaseSeed()
        {
            await frontier.EnqueueAsync("job",
                [new FrontierEntry(new Uri("https://a.test/later"), 1, 5, time.GetUtcNow().AddHours(1))], Token);
            return Assert.Single(await frontier.LeaseAsync(10, Token));
        }
    }

    [Fact]
    public async Task EnqueueAppliesScopeDepthDuplicatesAndPageLimit()
    {
        await using var frontier = OpenFrontier();
        await frontier.CreateJobAsync("job", new CrawlJobDefinition([new Uri("https://a.test/")],
            new CrawlScope(["a.test"], IncludeSubdomains: true), new CrawlLimits(4, 1)), Token);

        Assert.Equal(0, await frontier.EnqueueAsync("job",
        [
            Entry("https://a.test/", 1), Entry("https://other.test/", 1), Entry("https://nota.test/", 1),
            Entry("https://a.test/deep", 2), Entry("ftp://a.test/file", 1), Entry("https://user@a.test/", 1),
        ], Token));
        Assert.Equal(3, await frontier.EnqueueAsync("job",
        [
            Entry("https://a.test/1", 1), Entry("https://a.test/1", 1), Entry("https://sub.a.test/", 1),
            Entry("https://a.test/2", 1), Entry("https://a.test/3", 1),
        ], Token));
        await AssertJob(frontier, CrawlJobStatus.Running, new CrawlStatistics(4, 0, 0, 0, 0));
    }

    [Fact]
    public async Task ConcurrentFrontiersDoNotExceedThePageLimitOrShareLeases()
    {
        await using var first = OpenFrontier();
        await using var second = OpenFrontier();
        await first.CreateJobAsync("job", Job("https://a.test/") with
        {
            Scope = new CrawlScope([], AllowExternal: true), Limits = new CrawlLimits(30, 1),
        }, Token);

        await Task.WhenAll(Enumerable.Range(0, 10).Select(batch => (batch % 2 == 0 ? first : second)
            .EnqueueAsync("job", Enumerable.Range(0, 5)
                .Select(i => Entry($"https://h{batch}-{i}.test/", 1)).ToArray(), Token)));
        await AssertJob(first, CrawlJobStatus.Running, new CrawlStatistics(30, 0, 0, 0, 0));

        var leases = (await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(i => (i % 2 == 0 ? first : second).LeaseAsync(5, Token)))).SelectMany(batch => batch).ToArray();
        Assert.Equal(30, leases.Select(lease => lease.Url).Distinct().Count());
        Assert.Equal(30, leases.Length);

        await Task.WhenAll(leases.Select((lease, i) => (i % 2 == 0 ? first : second).CompleteAsync(lease, Token)));
        await AssertJob(first, CrawlJobStatus.Completed, new CrawlStatistics(0, 0, 30, 0, 0));
    }

    [Fact]
    public async Task RetryWaitsForServerDelayThenFailsAtTheAttemptLimit()
    {
        await using var frontier = OpenFrontier();
        await frontier.CreateJobAsync("job", Job("https://a.test/"), Token);
        var lease = Assert.Single(await frontier.LeaseAsync(1, Token));

        Assert.Equal(LeaseFailureResult.RetryScheduled,
            await frontier.FailAsync(lease, true, TimeSpan.FromHours(2), Token));
        Assert.Equal(LeaseFailureResult.LeaseLost, await frontier.FailAsync(lease, true, null, Token));
        time.Advance(TimeSpan.FromHours(2) - TimeSpan.FromSeconds(1));
        Assert.Empty(await frontier.LeaseAsync(1, Token));
        time.Advance(TimeSpan.FromSeconds(1));
        lease = Assert.Single(await frontier.LeaseAsync(1, Token));

        Assert.Equal(LeaseFailureResult.Failed, await frontier.FailAsync(lease, true, null, Token));
        await AssertJob(frontier, CrawlJobStatus.Completed, new CrawlStatistics(0, 0, 0, 1, 0));
    }

    [Fact]
    public async Task ReleaseDoesNotCountAnAttempt()
    {
        await using var frontier = OpenFrontier();
        await frontier.CreateJobAsync("job", Job("https://a.test/"), Token);
        for (int i = 0; i < 3; i++)
        {
            var lease = Assert.Single(await frontier.LeaseAsync(1, Token));
            Assert.Equal(1, lease.Attempt);
            Assert.True(await frontier.ReleaseAsync(lease, TimeSpan.FromSeconds(10), Token));
            Assert.Empty(await frontier.LeaseAsync(1, Token));
            time.Advance(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task PausedJobStopsLeasingUntilResumed()
    {
        await using var frontier = OpenFrontier();
        await frontier.CreateJobAsync("job", Job("https://a.test/", "https://b.test/"), Token);
        var outstanding = Assert.Single(await frontier.LeaseAsync(1, Token));

        Assert.True(await frontier.PauseJobAsync("job", Token));
        Assert.False(await frontier.PauseJobAsync("job", Token));
        Assert.Empty(await frontier.LeaseAsync(10, Token));
        Assert.True(await frontier.CompleteAsync(outstanding, Token));
        Assert.True(await frontier.ResumeJobAsync("job", Token));
        Assert.Single(await frontier.LeaseAsync(10, Token));
    }

    [Fact]
    public async Task CancelInvalidatesLeasesAndAllowsALaterJobToUseTheUrls()
    {
        await using var frontier = OpenFrontier();
        await frontier.CreateJobAsync("job", Job("https://a.test/", "https://b.test/"), Token);
        var lease = Assert.Single(await frontier.LeaseAsync(1, Token));

        Assert.True(await frontier.CancelJobAsync("job", Token));
        Assert.False(await frontier.CancelJobAsync("job", Token));
        Assert.False(await frontier.ResumeJobAsync("job", Token));
        Assert.False(await frontier.CompleteAsync(lease, Token));
        Assert.Equal(0, await frontier.EnqueueAsync("job", [Entry("https://a.test/new", 1)], Token));
        Assert.Empty(await frontier.LeaseAsync(10, Token));

        await frontier.CreateJobAsync("later", Job("https://a.test/", "https://b.test/"), Token);
        Assert.Equal(2, (await frontier.LeaseAsync(10, Token)).Count);
        await AssertJob(frontier, CrawlJobStatus.Cancelled, new CrawlStatistics(0, 0, 0, 0, 2));
    }

    [Fact]
    public async Task RepeatedCreationReturnsTheExistingJob()
    {
        await using var frontier = OpenFrontier();
        await frontier.CreateJobAsync("job", Job("https://a.test/"), Token);
        var repeated = await frontier.CreateJobAsync("job", Job("https://b.test/"), Token);

        Assert.Equal("https://a.test/", Assert.Single(repeated.Definition.Seeds).AbsoluteUri);
        Assert.Equal(1, repeated.Statistics.Pending);
        Assert.Null(await frontier.GetJobAsync("missing", Token));
    }

    [Theory]
    [InlineData("ftp://a.test/")]
    [InlineData("https://user:secret@a.test/")]
    [InlineData("https://a.test/#part")]
    public async Task UnsupportedSeedsAreRejected(string seed)
    {
        await using var frontier = OpenFrontier();
        await Assert.ThrowsAsync<ArgumentException>(() => frontier.CreateJobAsync("job", Job(seed), Token));
    }

    [Fact]
    public async Task MalformedPageAndConditionalRefreshSurviveRestart()
    {
        var options = new DatabaseOptions { Path = DatabasePath };
        await using var outbox = new IndexOutbox(options);
        await using (var frontier = OpenFrontier())
        {
            await frontier.CreateJobAsync("job", Job("https://a.test/"), Token);
            var lease = Assert.Single(await frontier.LeaseAsync(1, Token));
            var extractor = new AngleSharpPageExtractor(new UrlNormalizer());
            var page = await extractor.ExtractAsync(lease.Url,
                "<p>hello<img src='/image.png'><a href='/next'>next<a href='https://b.test/'>away", Token);
            var result = new FetchResult(FetchOutcome.Ok, lease.Url, ETag: "tag");
            Assert.True(await frontier.SaveAsync(lease, result, page, Token));
            Assert.False(await frontier.SaveAsync(lease, result, page, Token));
            var next = Assert.Single(await frontier.LeaseAsync(5, Token));
            Assert.Equal("/next", next.Url.AbsolutePath);
            await frontier.CompleteAsync(next, Token);
        }

        await using var restarted = OpenFrontier();
        Assert.Empty(await restarted.LeaseAsync(1, Token));
        time.Advance(crawling.RefreshInterval);
        var refresh = Assert.Single(await restarted.LeaseAsync(1, Token));
        Assert.Equal("tag", (await restarted.PrepareAsync(refresh, Token)).ETag);
        Assert.True(await restarted.SaveAsync(refresh, new(FetchOutcome.NotModified, refresh.Url), null, Token));
        var document = Assert.Single((await outbox.ReadAsync(Token)).Changes).Document!;
        Assert.Single(document.Media);
        Assert.Contains("hello", document.Body);
        Assert.Equal(time.GetUtcNow().ToUnixTimeMilliseconds(),
            new DocumentStorage(DatabasePath).FindByUrl(refresh.Url.AbsoluteUri, Token)!.FetchedAt);
    }

    [Fact]
    public async Task HostedCrawlerHonoursRetryAfterBeforePersisting()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        await using var frontier = OpenFrontier();
        await frontier.CreateJobAsync("job", Job("https://a.test/"), token);
        var fetcher = new LimitedFetcher();
        using var worker = new CrawlWorker(frontier, fetcher, new AngleSharpPageExtractor(new UrlNormalizer()),
            Options.Create(crawling), NullLogger<CrawlWorker>.Instance);
        await worker.StartAsync(token);
        await fetcher.FirstAttempt.Task.WaitAsync(token);
        while ((await frontier.GetJobAsync("job", token))!.Statistics.Leased != 0)
            await Task.Delay(10, token);
        time.Advance(TimeSpan.FromMinutes(9));
        Assert.Empty(await frontier.LeaseAsync(1, token));
        time.Advance(TimeSpan.FromMinutes(1));
        await using var outbox = new IndexOutbox(new DatabaseOptions { Path = DatabasePath });
        while ((await outbox.ReadAsync(token)).Pending == 0)
            await Task.Delay(25, token);
        await worker.StopAsync(token);
        Assert.Equal("success", Assert.Single((await outbox.ReadAsync(token)).Changes).Document!.Body);
    }

    private sealed class LimitedFetcher : ICrawlFetcher
    {
        public TaskCompletionSource FirstAttempt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<FetchResult> FetchAsync(FetchRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(FirstAttempt.TrySetResult()
                ? new FetchResult(FetchOutcome.RateLimited, request.Url, RetryAfter: TimeSpan.FromMinutes(10))
                : new FetchResult(FetchOutcome.Ok, request.Url, Content: "<p>success"u8.ToArray()));
    }

    private AsyncCrawlFrontier OpenFrontier() => new(new DatabaseOptions { Path = DatabasePath }, crawling, time);

    private static CrawlJobDefinition Job(params string[] seeds) =>
        new(seeds.Select(seed => new Uri(seed)).ToArray(), CrawlScope.SeedHosts, new CrawlLimits());

    private static FrontierEntry Entry(string url, int depth) => new(new Uri(url), depth);

    private static async Task AssertJob(ICrawlFrontier frontier, CrawlJobStatus status, CrawlStatistics statistics)
    {
        var job = await frontier.GetJobAsync("job", Token);
        Assert.NotNull(job);
        Assert.Equal(status, job.Status);
        Assert.Equal(statistics, job.Statistics);
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan duration) => now += duration;
    }
}
