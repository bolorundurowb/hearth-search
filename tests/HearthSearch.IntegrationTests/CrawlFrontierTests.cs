using System.Collections.Concurrent;
using System.Net;
using HearthSearch.Api;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using HearthSearch.Crawling;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Crawling;
using HearthSearch.Infrastructure.Persistence;
using Xunit;
using OmniAssert;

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
            original = (await frontier.LeaseAsync(10, Token)).RequireSingle();
        }

        await using var restarted = OpenFrontier();
        Ensure.Must(await restarted.LeaseAsync(10, Token)).BeEmpty();
        time.Advance(crawling.LeaseDuration);
        var recovered = (await restarted.LeaseAsync(10, Token)).RequireSingle();

        Ensure.Must(recovered.Url).Be(original.Url);
        Ensure.Must(recovered.Attempt).Be(2);
        Ensure.Must(await restarted.CompleteAsync(original, Token)).BeFalse();
        Ensure.Must((object?)(await restarted.RenewAsync(original, Token))).BeNull();
        Ensure.Must(await restarted.CompleteAsync(recovered, Token)).BeTrue();
        await AssertJob(restarted, CrawlJobStatus.Completed, new CrawlStatistics(0, 0, 1, 0, 0));
    }

    [Fact]
    public async Task RenewedLeaseIsNotRecoveredAtItsOriginalExpiry()
    {
        await using var frontier = OpenFrontier();
        await frontier.CreateJobAsync("job", Job("https://a.test/"), Token);
        var lease = (await frontier.LeaseAsync(1, Token)).RequireSingle();
        time.Advance(crawling.LeaseDuration / 2);
        var renewed = await frontier.RenewAsync(lease, Token);
        time.Advance(crawling.LeaseDuration / 2);

        Ensure.Must((object?)(renewed)).NotBeNull();
        Ensure.Must(await frontier.LeaseAsync(1, Token)).BeEmpty();
        Ensure.Must(await frontier.CompleteAsync(renewed, Token)).BeTrue();
    }

    [Fact]
    public async Task RepeatedlyExpiredLeaseFailsTheUrlAndFinishesTheJob()
    {
        await using var frontier = OpenFrontier();
        await frontier.CreateJobAsync("job", Job("https://a.test/"), Token);
        for (int attempt = 0; attempt < crawling.MaximumAttempts; attempt++)
        {
            (await frontier.LeaseAsync(1, Token)).RequireSingle();
            time.Advance(crawling.LeaseDuration);
        }

        Ensure.Must(await frontier.LeaseAsync(1, Token)).BeEmpty();
        await AssertJob(frontier, CrawlJobStatus.Completed, new CrawlStatistics(0, 0, 0, 1, 0));
        Ensure.Must(((await frontier.ProgressAsync("job", Token))!.Failures).RequireSingle().Reason).Be("TransientError");
    }

    [Fact]
    public async Task RepeatedlyExpiredLeaseKeepsARecurringSiteOnItsSchedule()
    {
        await using var frontier = OpenFrontier();
        var scope = new CrawlScope(["a.test"]) { IntervalHours = 6 };
        await frontier.CreateJobAsync("job", Job("https://a.test/") with { Scope = scope }, Token);
        for (int attempt = 0; attempt < crawling.MaximumAttempts; attempt++)
        {
            (await frontier.LeaseAsync(1, Token)).RequireSingle();
            time.Advance(crawling.LeaseDuration);
        }

        Ensure.Must(await frontier.LeaseAsync(1, Token)).BeEmpty();
        var progress = (await frontier.ProgressAsync("job", Token))!;
        Ensure.Must(progress.Job.Status).Be(CrawlJobStatus.Running);
        Ensure.Must(progress.NextVisit).Be(time.GetUtcNow().AddHours(6).ToUnixTimeMilliseconds());
        (progress.Failures).RequireSingle();
        time.Advance(TimeSpan.FromHours(6));
        Ensure.Must((await frontier.LeaseAsync(1, Token)).RequireSingle().Attempt).Be(1);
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
            leases.Add((await frontier.LeaseAsync(1, Token)).RequireSingle());
        Ensure.Must(leases.Select(lease => lease.Url.AbsoluteUri)).BeSequenceEqual(["https://a.test/high", "https://b.test/", "https://c.test/"]);

        Ensure.Must((await frontier.LeaseAsync(10, Token)).RequireSingle().Url.AbsoluteUri).Be("https://a.test/");
        Ensure.Must(await frontier.LeaseAsync(10, Token)).BeEmpty();
        Ensure.Must(await frontier.CompleteAsync(leases[0], Token)).BeTrue();
        Ensure.Must((await frontier.LeaseAsync(10, Token)).RequireSingle().Url.AbsoluteUri).Be("https://a.test/low");
    }

    [Fact]
    public async Task EntriesAreNotLeasedBeforeTheirDueTime()
    {
        await using var frontier = OpenFrontier();
        await frontier.CreateJobAsync("job", Job("https://a.test/"), Token);
        Ensure.Must(await frontier.CompleteAsync(await AddThenLeaseSeed(), Token)).BeTrue();

        Ensure.Must(await frontier.LeaseAsync(1, Token)).BeEmpty();
        time.Advance(TimeSpan.FromHours(1));
        Ensure.Must((await frontier.LeaseAsync(1, Token)).RequireSingle().Url.AbsoluteUri).Be("https://a.test/later");

        async Task<CrawlLease> AddThenLeaseSeed()
        {
            await frontier.EnqueueAsync("job",
                [new FrontierEntry(new Uri("https://a.test/later"), 1, 5, time.GetUtcNow().AddHours(1))], Token);
            return (await frontier.LeaseAsync(10, Token)).RequireSingle();
        }
    }

    [Fact]
    public async Task EnqueueAppliesScopeDepthDuplicatesAndPageLimit()
    {
        await using var frontier = OpenFrontier();
        await frontier.CreateJobAsync("job", new CrawlJobDefinition([new Uri("https://a.test/")],
            new CrawlScope(["a.test"], IncludeSubdomains: true), new CrawlLimits(4, 1)), Token);

        Ensure.Must(await frontier.EnqueueAsync("job",
        [
            Entry("https://a.test/", 1), Entry("https://other.test/", 1), Entry("https://nota.test/", 1),
            Entry("https://a.test/deep", 2), Entry("ftp://a.test/file", 1), Entry("https://user@a.test/", 1),
        ], Token)).Be(0);
        Ensure.Must(await frontier.EnqueueAsync("job",
        [
            Entry("https://a.test/1", 1), Entry("https://a.test/1", 1), Entry("https://sub.a.test/", 1),
            Entry("https://a.test/2", 1), Entry("https://a.test/3", 1),
        ], Token)).Be(3);
        await AssertJob(frontier, CrawlJobStatus.Running, new CrawlStatistics(4, 0, 0, 0, 0));
    }

    [Fact]
    public async Task ExcludedHostsStayOutOfOpenWebJobsAndCanReturnAfterRestart()
    {
        var scope = new CrawlScope(["a.test"], AllowExternal: true)
        {
            IntervalHours = 6,
            ExcludedHosts = ["blocked.test"]
        };
        await using (var frontier = OpenFrontier())
        {
            await frontier.CreateJobAsync("job", new CrawlJobDefinition([new Uri("https://a.test/")],
                scope, new CrawlLimits(10, 2)), Token);
            Ensure.Must(await frontier.EnqueueAsync("job",
            [
                Entry("https://ok.test/", 1), Entry("https://blocked.test/", 1), Entry("https://sub.blocked.test/", 1)
            ], Token)).Be(1);
            var unrestricted = scope with { ExcludedHosts = [] };
            Ensure.Must(await frontier.EditAsync("job", unrestricted, Token)).BeTrue();
            Ensure.Must(await frontier.EnqueueAsync("job", [Entry("https://blocked.test/", 1)], Token)).Be(1);
        }

        await using var restarted = OpenFrontier();
        Ensure.Must((await restarted.GetJobAsync("job", Token))!.Definition.Scope.ExcludedHosts).BeEmpty();
    }

    [Fact]
    public async Task OpenWebJobsEnqueuePublicLinksAndKeepSiteScopedJobsOnTheSeedHost()
    {
        await using var frontier = OpenFrontier();
        var extractor = new AngleSharpPageExtractor(new UrlNormalizer());
        await frontier.CreateJobAsync("open", new CrawlJobDefinition([new Uri("https://a.test/")],
            new CrawlScope(["a.test"], AllowExternal: true), new CrawlLimits(10, 2)), Token);

        var openSeed = (await frontier.LeaseAsync(1, Token)).RequireSingle();
        var openPage = await extractor.ExtractAsync(openSeed.Url, "<a href='https://other.test/page'>Elsewhere</a>", Token);
        Ensure.Must(await frontier.SaveAsync(openSeed, new(FetchOutcome.Ok, openSeed.Url), openPage, Token)).BeTrue();
        Ensure.Must((await frontier.LeaseAsync(1, Token)).RequireSingle().Url).Be(new Uri("https://other.test/page"));

        await frontier.CreateJobAsync("site", Job("https://b.test/"), Token);
        var siteSeed = (await frontier.LeaseAsync(1, Token)).RequireSingle();
        Ensure.Must(siteSeed.JobId).Be("site");
        var sitePage = await extractor.ExtractAsync(siteSeed.Url, "<a href='https://other.test/again'>Elsewhere</a>", Token);
        Ensure.Must(await frontier.SaveAsync(siteSeed, new(FetchOutcome.Ok, siteSeed.Url), sitePage, Token)).BeTrue();
        Ensure.Must(await frontier.LeaseAsync(1, Token)).BeEmpty();
    }

    [Fact]
    public async Task OpenWebCrawlKeepsDiscoveringHostsAcrossPauseAndRestartUntilItsBudget()
    {
        const int budget = 60;
        await using (var frontier = OpenFrontier())
        {
            await frontier.CreateJobAsync("job", new CrawlJobDefinition([new Uri("https://h0.test/")],
                new CrawlScope([], AllowExternal: true), new CrawlLimits(budget, null)), Token);
            // One new host for each page takes discovery past every site-scoped depth limit.
            for (int depth = 0; depth < 25; depth++)
                await Visit(frontier, depth, $"https://h{depth + 1}.test/");
            Ensure.Must(await frontier.PauseJobAsync("job", Token)).BeTrue();
        }

        await using var restarted = OpenFrontier();
        Ensure.Must(await restarted.LeaseAsync(10, Token)).BeEmpty();
        Ensure.Must(await restarted.ResumeJobAsync("job", Token)).BeTrue();
        await Visit(restarted, 25, Enumerable.Range(26, 200).Select(i => $"https://h{i}.test/").ToArray());

        await AssertJob(restarted, CrawlJobStatus.Running, new CrawlStatistics(budget, 0, 0, 0, 0));
        Ensure.Must(await restarted.EnqueueAsync("job", [Entry("https://late.test/", 1)], Token)).Be(0);

        // The budget ends discovery. Accepted pages are still visited.
        var remaining = await restarted.LeaseAsync(budget, Token);
        Ensure.Must(remaining.Count).Be(budget - 26);
        foreach (var lease in remaining)
            Ensure.Must(await restarted.SaveAsync(lease, new(FetchOutcome.Ok, lease.Url),
                await Page(lease, lease.Url.AbsoluteUri + "more"), Token)).BeTrue();
        Ensure.Must(await restarted.LeaseAsync(budget, Token)).BeEmpty();
        await AssertJob(restarted, CrawlJobStatus.Running, new CrawlStatistics(budget, 0, 0, 0, 0));

        static async Task Visit(AsyncCrawlFrontier frontier, int depth, params string[] links)
        {
            var lease = (await frontier.LeaseAsync(10, Token)).RequireSingle();
            Ensure.Must(lease.Depth).Be(depth);
            Ensure.Must(lease.Url.AbsoluteUri).Be($"https://h{depth}.test/");
            Ensure.Must(await frontier.SaveAsync(lease, new(FetchOutcome.Ok, lease.Url), await Page(lease, links), Token)).BeTrue();
        }

        static Task<ExtractedPage> Page(CrawlLease lease, params string[] links) =>
            new AngleSharpPageExtractor(new UrlNormalizer()).ExtractAsync(lease.Url,
                string.Concat(links.Select(link => $"<a href='{link}'>Next</a>")), Token);
    }

    [Fact]
    public async Task SiteScopedJobsStoredBeforeOpenWebCrawlsKeepTheirScope()
    {
        await using (var frontier = OpenFrontier())
            await frontier.CreateJobAsync("job", Job("https://a.test/"), Token);
        using (var connection = DatabaseConnection.Open(DatabasePath))
            DatabaseConnection.Execute(connection, """
                UPDATE crawl_jobs SET limits = '{"MaximumPages":100,"MaximumDepth":3}', scope =
                '{"AllowedHosts":["a.test"],"IncludeSubdomains":false,"AllowExternal":false,"FirstVisit":null,"IntervalHours":24,"ExcludedPaths":["/private/"]}'
                """);

        await using var upgraded = OpenFrontier();
        var definition = (await upgraded.GetJobAsync("job", Token))!.Definition;
        Ensure.Must(definition.Scope.AllowExternal).BeFalse();
        Ensure.Must(definition.Scope.ExcludedHosts).BeEmpty();
        Ensure.Must(definition.Limits).Be(new CrawlLimits(100, 3));

        var seed = (await upgraded.LeaseAsync(1, Token)).RequireSingle();
        var page = await new AngleSharpPageExtractor(new UrlNormalizer()).ExtractAsync(seed.Url,
            "<a href='https://b.test/'>Away</a><a href='/private/x'>Private</a><a href='/next'>Next</a>", Token);
        Ensure.Must(await upgraded.SaveAsync(seed, new(FetchOutcome.Ok, seed.Url), page, Token)).BeTrue();
        Ensure.Must((await upgraded.LeaseAsync(10, Token)).RequireSingle().Url).Be(new Uri("https://a.test/next"));
    }

    [Fact]
    public async Task ProgressReportsTheLargestDiscoveredHosts()
    {
        await using var frontier = OpenFrontier();
        var scope = new CrawlScope([], AllowExternal: true);
        await frontier.CreateJobAsync("job", new CrawlJobDefinition([new Uri("https://seed.test/")],
            scope, new CrawlLimits(100, null)), Token);
        await frontier.CreateJobAsync("other", Job("https://unrelated.test/"), Token);
        await frontier.EnqueueAsync("job", Enumerable.Range(10, 12).Select(i => Entry($"https://h{i}.test/", 1))
            .Concat([Entry("https://h21.test/more", 1),
                new FrontierEntry(new Uri("https://h21.test/later"), 1, DueAt: time.GetUtcNow().AddHours(1))])
            .ToArray(), Token);

        var progress = (await frontier.ProgressAsync("job", Token))!;
        Ensure.Must(progress.HostCount).Be(13);
        Ensure.Must(progress.Due).Be(14L);
        Ensure.Must(progress.Hosts.Count).Be(10);
        Ensure.Must(progress.Hosts[0]).Be(new HostProgress("h21.test", 3, 2));
        Ensure.Must(progress.Hosts[1]).Be(new HostProgress("h10.test", 1, 1));

        Ensure.Must(await frontier.EditAsync("job",
            new CrawlScope(["seed.test"], AllowExternal: true) { ExcludedHosts = ["h21.test"] }, Token)).BeTrue();
        progress = (await frontier.ProgressAsync("job", Token))!;
        Ensure.Must(progress.HostCount).Be(12);
        Ensure.Must(progress.Due).Be(12L);
        Ensure.Must(progress.Hosts.Any(host => host.Host == "h21.test")).BeFalse();
    }

    [Fact]
    public async Task HostedOpenWebCrawlAppliesPoliciesOnNewHostsAcrossRestartAndCancellation()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        crawling.PerHostMinimumDelay = TimeSpan.Zero;
        var web = new StubWeb();

        await using (var frontier = OpenFrontier())
        {
            await frontier.CreateJobAsync("job", new CrawlJobDefinition([new Uri("https://seed.test/")],
                new CrawlScope([], AllowExternal: true) { ExcludedHosts = ["excluded.test"] },
                new CrawlLimits(50, null)), token);
            await CrawlAsync(frontier, async () =>
            {
                await web.Held.Task.WaitAsync(token);
                while ((await frontier.ProgressAsync("job", token))!.Failures.Count < 3)
                    await Task.Delay(10, token);
            });

            var failures = (await frontier.ProgressAsync("job", token))!.Failures
                .Select(failure => $"{failure.Host} {failure.Reason}").Order(StringComparer.Ordinal).ToArray();
            Ensure.Must(failures).BeSequenceEqual([
                "internal.test BlockedByPolicy", "redirect.test BlockedByPolicy", "robots.test BlockedByRobots"]);
        }

        // The page that was being fetched at shutdown leads to another new host after the restart.
        web.Hold = false;
        await using var restarted = OpenFrontier();
        await CrawlAsync(restarted, async () =>
        {
            while ((await restarted.ProgressAsync("job", token))!.Visits < 3)
                await Task.Delay(10, token);
        });
        var progress = (await restarted.ProgressAsync("job", token))!;
        Ensure.Must(progress.Hosts.Select(host => host.Host).ToArray()).BeSequenceEqual([
            "internal.test", "last.test", "open.test", "redirect.test", "robots.test", "seed.test"]);
        Ensure.Must(progress.Job.Status).Be(CrawlJobStatus.Running);

        Ensure.Must(await restarted.CancelJobAsync("job", token)).BeTrue();
        time.Advance(crawling.RefreshInterval);
        Ensure.Must(await restarted.LeaseAsync(10, token)).BeEmpty();

        var requested = web.Requests.Distinct().ToArray();
        Ensure.Must(requested).Contain("https://robots.test/robots.txt");
        Ensure.Must(requested).Contain("https://last.test/");
        foreach (string refused in new[] { "https://robots.test/", "https://internal.test/", "https://excluded.test/" })
            Ensure.Must(requested.Contains(refused)).BeFalse();

        async Task CrawlAsync(AsyncCrawlFrontier frontier, Func<Task> finished)
        {
            using var client = new HttpClient(web, disposeHandler: false);
            using var limiter = new HostRateLimiter(crawling, TimeProvider.System);
            var fetcher = new CrawlHttpFetcher(client, crawling, new DestinationValidator(crawling, web),
                new RobotsPolicy(client, crawling, time), limiter, time);
            using var worker = new CrawlWorker(frontier, fetcher, new AngleSharpPageExtractor(new UrlNormalizer()),
                Options.Create(crawling), NullLogger<CrawlWorker>.Instance);
            await worker.StartAsync(token);
            await finished();
            await worker.StopAsync(token);
        }
    }

    [Fact]
    public async Task OpenWebCrawlCompletesWhenNoEligibleUrlsRemain()
    {
        await using var frontier = OpenFrontier();
        await frontier.CreateJobAsync("job", new CrawlJobDefinition([new Uri("https://a.test/")],
            new CrawlScope([], AllowExternal: true), new CrawlLimits(50, null)), Token);
        var lease = (await frontier.LeaseAsync(1, Token)).RequireSingle();
        Ensure.Must(await frontier.FailAsync(lease, false, null, Token)).Be(LeaseFailureResult.Failed);
        await AssertJob(frontier, CrawlJobStatus.Completed, new CrawlStatistics(0, 0, 0, 1, 0));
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
        Ensure.Must(leases.Select(lease => lease.Url).Distinct().Count()).Be(30);
        Ensure.Must(leases.Length).Be(30);

        await Task.WhenAll(leases.Select((lease, i) => (i % 2 == 0 ? first : second).CompleteAsync(lease, Token)));
        await AssertJob(first, CrawlJobStatus.Completed, new CrawlStatistics(0, 0, 30, 0, 0));
    }

    [Fact]
    public async Task RetryWaitsForServerDelayThenFailsAtTheAttemptLimit()
    {
        await using var frontier = OpenFrontier();
        await frontier.CreateJobAsync("job", Job("https://a.test/"), Token);
        var lease = (await frontier.LeaseAsync(1, Token)).RequireSingle();

        Ensure.Must(await frontier.FailAsync(lease, true, TimeSpan.FromHours(2), Token)).Be(LeaseFailureResult.RetryScheduled);
        Ensure.Must(await frontier.FailAsync(lease, true, null, Token)).Be(LeaseFailureResult.LeaseLost);
        time.Advance(TimeSpan.FromHours(2) - TimeSpan.FromSeconds(1));
        Ensure.Must(await frontier.LeaseAsync(1, Token)).BeEmpty();
        time.Advance(TimeSpan.FromSeconds(1));
        lease = (await frontier.LeaseAsync(1, Token)).RequireSingle();

        Ensure.Must(await frontier.FailAsync(lease, true, null, Token)).Be(LeaseFailureResult.Failed);
        await AssertJob(frontier, CrawlJobStatus.Completed, new CrawlStatistics(0, 0, 0, 1, 0));
    }

    [Fact]
    public async Task ReleaseDoesNotCountAnAttempt()
    {
        await using var frontier = OpenFrontier();
        await frontier.CreateJobAsync("job", Job("https://a.test/"), Token);
        for (int i = 0; i < 3; i++)
        {
            var lease = (await frontier.LeaseAsync(1, Token)).RequireSingle();
            Ensure.Must(lease.Attempt).Be(1);
            Ensure.Must(await frontier.ReleaseAsync(lease, TimeSpan.FromSeconds(10), Token)).BeTrue();
            Ensure.Must(await frontier.LeaseAsync(1, Token)).BeEmpty();
            time.Advance(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task PausedJobStopsLeasingUntilResumed()
    {
        await using var frontier = OpenFrontier();
        await frontier.CreateJobAsync("job", Job("https://a.test/", "https://b.test/"), Token);
        var outstanding = (await frontier.LeaseAsync(1, Token)).RequireSingle();

        Ensure.Must(await frontier.PauseJobAsync("job", Token)).BeTrue();
        Ensure.Must(await frontier.PauseJobAsync("job", Token)).BeFalse();
        Ensure.Must(await frontier.LeaseAsync(10, Token)).BeEmpty();
        Ensure.Must(await frontier.CompleteAsync(outstanding, Token)).BeTrue();
        Ensure.Must(await frontier.ResumeJobAsync("job", Token)).BeTrue();
        (await frontier.LeaseAsync(10, Token)).RequireSingle();
    }

    [Fact]
    public async Task CancelInvalidatesLeasesAndAllowsALaterJobToUseTheUrls()
    {
        await using var frontier = OpenFrontier();
        await frontier.CreateJobAsync("job", Job("https://a.test/", "https://b.test/"), Token);
        var lease = (await frontier.LeaseAsync(1, Token)).RequireSingle();

        Ensure.Must(await frontier.CancelJobAsync("job", Token)).BeTrue();
        Ensure.Must(await frontier.CancelJobAsync("job", Token)).BeFalse();
        Ensure.Must(await frontier.ResumeJobAsync("job", Token)).BeFalse();
        Ensure.Must(await frontier.CompleteAsync(lease, Token)).BeFalse();
        Ensure.Must(await frontier.EnqueueAsync("job", [Entry("https://a.test/new", 1)], Token)).Be(0);
        Ensure.Must(await frontier.LeaseAsync(10, Token)).BeEmpty();

        await frontier.CreateJobAsync("later", Job("https://a.test/", "https://b.test/"), Token);
        Ensure.Must((await frontier.LeaseAsync(10, Token)).Count).Be(2);
        await AssertJob(frontier, CrawlJobStatus.Cancelled, new CrawlStatistics(0, 0, 0, 0, 2));
    }

    [Fact]
    public async Task RepeatedCreationReturnsTheExistingJob()
    {
        await using var frontier = OpenFrontier();
        await frontier.CreateJobAsync("job", Job("https://a.test/"), Token);
        var repeated = await frontier.CreateJobAsync("job", Job("https://b.test/"), Token);

        Ensure.Must((repeated.Definition.Seeds).RequireSingle().AbsoluteUri).Be("https://a.test/");
        Ensure.Must(repeated.Statistics.Pending).Be(1);
        Ensure.Must((object?)(await frontier.GetJobAsync("missing", Token))).BeNull();
    }

    [Theory]
    [InlineData("ftp://a.test/")]
    [InlineData("https://user:secret@a.test/")]
    [InlineData("https://a.test/#part")]
    public async Task UnsupportedSeedsAreRejected(string seed)
    {
        await using var frontier = OpenFrontier();
        await Ensure.ThrowsAsync<ArgumentException>(() => frontier.CreateJobAsync("job", Job(seed), Token));
    }

    [Fact]
    public async Task MalformedPageAndConditionalRefreshSurviveRestart()
    {
        var options = new DatabaseOptions { Path = DatabasePath };
        await using var outbox = new IndexOutbox(options);
        await using (var frontier = OpenFrontier())
        {
            await frontier.CreateJobAsync("job", Job("https://a.test/"), Token);
            var lease = (await frontier.LeaseAsync(1, Token)).RequireSingle();
            var extractor = new AngleSharpPageExtractor(new UrlNormalizer());
            var page = await extractor.ExtractAsync(lease.Url,
                "<p>hello<img src='/image.png'><a href='/next'>next<a href='https://b.test/'>away", Token);
            var result = new FetchResult(FetchOutcome.Ok, lease.Url, ETag: "tag");
            Ensure.Must(await frontier.SaveAsync(lease, result, page, Token)).BeTrue();
            Ensure.Must(await frontier.SaveAsync(lease, result, page, Token)).BeFalse();
            var next = (await frontier.LeaseAsync(5, Token)).RequireSingle();
            Ensure.Must(next.Url.AbsolutePath).Be("/next");
            await frontier.CompleteAsync(next, Token);
        }

        await using var restarted = OpenFrontier();
        Ensure.Must(await restarted.LeaseAsync(1, Token)).BeEmpty();
        time.Advance(crawling.RefreshInterval);
        var refresh = (await restarted.LeaseAsync(1, Token)).RequireSingle();
        Ensure.Must((await restarted.PrepareAsync(refresh, Token)).ETag).Be("tag");
        Ensure.Must(await restarted.SaveAsync(refresh, new(FetchOutcome.NotModified, refresh.Url), null, Token)).BeTrue();
        var document = ((await outbox.ReadAsync(Token)).Changes).RequireSingle().Document!;
        (document.Media).RequireSingle();
        Ensure.Must(document.Body).Contain("hello");
        Ensure.Must(new DocumentStorage(DatabasePath).FindByUrl(refresh.Url.AbsoluteUri, Token)!.FetchedAt).Be(time.GetUtcNow().ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task IncomingAnchorsSurviveLateDiscoveryReplayAndRemoval()
    {
        var options = new DatabaseOptions { Path = DatabasePath };
        var extractor = new AngleSharpPageExtractor(new UrlNormalizer());
        string destination = "https://a.test/next";
        await using (var frontier = OpenFrontier())
        {
            await frontier.CreateJobAsync("job", Job("https://a.test/"), Token);
            var seed = (await frontier.LeaseAsync(1, Token)).RequireSingle();
            var page = await extractor.ExtractAsync(seed.Url, "<a href='/next'>Garden irrigation</a><a href='/next'>Menu</a>", Token);
            Ensure.Must(await frontier.SaveAsync(seed, new(FetchOutcome.Ok, seed.Url), page, Token)).BeTrue();
            var next = (await frontier.LeaseAsync(1, Token)).RequireSingle();
            var target = await extractor.ExtractAsync(next.Url, "<title>Reference</title><p>Details</p>", Token);
            Ensure.Must(await frontier.SaveAsync(next, new(FetchOutcome.Ok, next.Url), target, Token)).BeTrue();
        }
        await using (var outbox = new IndexOutbox(options))
        {
            var initial = await outbox.ReadAsync(Token);
            var document = (initial.Changes).Where(c => c.Document?.CanonicalUrl == destination).RequireSingle().Document!;
            Ensure.Must(document.IncomingAnchors).BeSequenceEqual(["Garden irrigation"]);
            await outbox.AcknowledgeAsync(initial.Changes.Select(c => c.Sequence).ToArray(), Token);
            Ensure.Must((await outbox.ScanAsync("", await outbox.LastIdAsync(Token), Token)).Single(d => d.CanonicalUrl == destination).IncomingAnchors).BeSequenceEqual(["Garden irrigation"]);
        }
        time.Advance(crawling.RefreshInterval);
        await using (var frontier = OpenFrontier())
        {
            var seed = (await frontier.LeaseAsync(1, Token)).RequireSingle();
            Ensure.Must(seed.Url.AbsolutePath).Be("/");
            var page = await extractor.ExtractAsync(seed.Url, "<p>Removed link</p>", Token);
            Ensure.Must(await frontier.SaveAsync(seed, new(FetchOutcome.Ok, seed.Url), page, Token)).BeTrue();
        }
        await using (var outbox = new IndexOutbox(options))
        {
            var change = ((await outbox.ReadAsync(Token)).Changes).Where(c => c.Document?.CanonicalUrl == destination).RequireSingle();
            Ensure.Must(change.Document!.IncomingAnchors!).BeEmpty();
            Ensure.Must(change.Document.Version).Be(2);
            Ensure.Must((await outbox.ScanAsync("", await outbox.LastIdAsync(Token), Token)).Single(d => d.CanonicalUrl == destination).IncomingAnchors!).BeEmpty();
        }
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
        Ensure.Must(await frontier.LeaseAsync(1, token)).BeEmpty();
        time.Advance(TimeSpan.FromMinutes(1));
        await using var outbox = new IndexOutbox(new DatabaseOptions { Path = DatabasePath });
        while ((await outbox.ReadAsync(token)).Pending == 0)
            await Task.Delay(25, token);
        await worker.StopAsync(token);
        Ensure.Must(((await outbox.ReadAsync(token)).Changes).RequireSingle().Document!.Body).Be("success");
    }

    [Fact]
    public async Task ScheduleEditsInvalidateExcludedWorkAndSurviveRestart()
    {
        var schedule = new CrawlScope(["a.test"], true)
        {
            IntervalHours = 6,
            FirstVisit = time.GetUtcNow().AddHours(1)
        };
        var definition = Job("https://a.test/") with { Scope = schedule };
        await using (var frontier = OpenFrontier())
        {
            await frontier.CreateJobAsync("managed", definition, Token);
            Ensure.Must(await frontier.LeaseAsync(1, Token)).BeEmpty();
            time.Advance(TimeSpan.FromHours(1));
            var seed = (await frontier.LeaseAsync(1, Token)).RequireSingle();
            var extractor = new AngleSharpPageExtractor(new UrlNormalizer());
            var page = await extractor.ExtractAsync(seed.Url,
                "<p>Seed</p><a href='/private/a'>One</a><a href='https://sub.a.test/b'>Two</a>", Token);
            Ensure.Must(await frontier.SaveAsync(seed, new(FetchOutcome.Ok, seed.Url), page, Token)).BeTrue();
            var leased = (await frontier.LeaseAsync(1, Token)).RequireSingle();
            var restricted = new CrawlScope(["a.test"]) { IntervalHours = 2, ExcludedPaths = ["/private/"] };
            Ensure.Must(await frontier.EditAsync("managed", restricted, Token)).BeTrue();
            Ensure.Must(await frontier.CompleteAsync(leased, Token)).BeFalse();
            Ensure.Must(await frontier.LeaseAsync(2, Token)).BeEmpty();
            Ensure.Must(await frontier.EnqueueAsync("managed", [Entry("https://a.test/private/x", 1)], Token)).Be(0);
            Ensure.Must(await frontier.PauseJobAsync("managed", Token)).BeTrue();
        }

        await using var restarted = OpenFrontier();
        var duplicate = await restarted.CreateJobAsync("again", definition, Token);
        Ensure.Must(duplicate.Id).Be("managed");
        var progress = (await restarted.ProgressAsync("managed", Token))!;
        Ensure.Must(progress.Visits).Be(1L);
        Ensure.Must(progress.Job.Statistics.Cancelled).Be(2);
        Ensure.Must(progress.NextVisit).Be(time.GetUtcNow().AddHours(6).ToUnixTimeMilliseconds());
        Ensure.Must((object?)(progress.FirstDocument)).NotBeNull();
        Ensure.Must(progress.Due).Be(0L);
        Ensure.Must((await restarted.JobsAsync("", "", 1, Token)).Jobs.RequireSingle().NextVisit).Be(progress.NextVisit);
        time.Advance(TimeSpan.FromHours(6));
        Ensure.Must((await restarted.ProgressAsync("managed", Token))!.Due).Be(1L);
        Ensure.Must(await restarted.LeaseAsync(1, Token)).BeEmpty();
        Ensure.Must(await restarted.ResumeJobAsync("managed", Token)).BeTrue();
        var refresh = (await restarted.LeaseAsync(5, Token)).RequireSingle();
        Ensure.Must(await restarted.SaveAsync(refresh, new(FetchOutcome.NotModified, refresh.Url), null, Token)).BeTrue();
        Ensure.Must((await restarted.ProgressAsync("managed", Token))!.NextVisit).Be(time.GetUtcNow().AddHours(2).ToUnixTimeMilliseconds());
        Ensure.Must(await restarted.EditAsync("managed", schedule, Token)).BeTrue();
        Ensure.Must((await restarted.GetJobAsync("managed", Token))!.Statistics.Pending).Be(3);
    }

    [Fact]
    public async Task FilteredHistoryAndSafeFailureDetailsSurviveCancellationAndRestart()
    {
        await using (var frontier = OpenFrontier())
        {
            for (int i = 0; i < 11; i++)
            {
                var job = Job($"https://a.test/{i}?secret=hidden") with
                {
                    Scope = new CrawlScope(["a.test"]) { IntervalHours = 1 }
                };
                await frontier.CreateJobAsync($"job{i}", job, Token);
                var lease = (await frontier.LeaseAsync(1, Token)).RequireSingle();
                await frontier.FailAsync(lease, false, null, FetchOutcome.BlockedByRobots, Token);
                Ensure.Must(await frontier.CancelJobAsync(lease.JobId, Token)).BeTrue();
                Ensure.Must(await frontier.CancelJobAsync(lease.JobId, Token)).BeFalse();
            }
        }

        await using var reopened = OpenFrontier();
        var first = await reopened.JobsAsync("a.test", "cancelled", 1, Token);
        Ensure.Must(first.More).BeTrue();
        Ensure.Must(first.Jobs.Count).Be(10);
        Ensure.Must(first.Jobs[0].Id).Be("job10");
        Ensure.Must(first.Failures[0].Host).Be("a.test");
        Ensure.Must(first.Failures[0].Reason).Be("BlockedByRobots");
        Ensure.Must(System.Text.Json.JsonSerializer.Serialize(first)).NotContain("hidden");
        Ensure.Must(((await reopened.JobsAsync("a.test", "", 2, Token)).Jobs).RequireSingle().Id).Be("job0");
        Ensure.Must((await reopened.JobsAsync("other.test", "", 1, Token)).Jobs).BeEmpty();
        Ensure.Must((await reopened.JobsAsync("", "running", 1, Token)).Jobs).BeEmpty();
        Ensure.Must(await reopened.EditAsync("job0", new CrawlScope(["a.test"]), Token)).BeFalse();
    }

    private sealed class LimitedFetcher : ICrawlFetcher
    {
        public TaskCompletionSource FirstAttempt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<FetchResult> FetchAsync(FetchRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(FirstAttempt.TrySetResult()
                ? new FetchResult(FetchOutcome.RateLimited, request.Url, RetryAfter: TimeSpan.FromMinutes(10))
                : new FetchResult(FetchOutcome.Ok, request.Url, Content: "<p>success"u8.ToArray()));
    }

    private sealed class StubWeb : HttpMessageHandler, IDnsResolver
    {
        public ConcurrentQueue<string> Requests { get; } = new();
        public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Hold = true;

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) =>
            Task.FromResult(new[] { IPAddress.Parse(host == "internal.test" ? "10.0.0.5" : "93.184.216.34") });

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.AbsoluteUri;
            Requests.Enqueue(url);
            if (url == "https://open.test/" && Hold)
            {
                Held.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            if (url == "https://redirect.test/")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://internal.test/");
                return redirect;
            }

            string? body = url switch
            {
                "https://robots.test/robots.txt" => "User-agent: *\nDisallow: /",
                "https://seed.test/" => string.Concat(new[] { "open", "robots", "internal", "redirect", "excluded" }
                    .Select(host => $"<a href='https://{host}.test/'>{host}</a>")),
                "https://open.test/" => "<a href='https://last.test/'>Last</a>",
                "https://last.test/" => "<p>Last page",
                _ => null
            };
            return body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }

    private AsyncCrawlFrontier OpenFrontier() => new(new DatabaseOptions { Path = DatabasePath }, crawling, time);

    private static CrawlJobDefinition Job(params string[] seeds) =>
        new(seeds.Select(seed => new Uri(seed)).ToArray(), CrawlScope.SeedHosts, new CrawlLimits());

    private static FrontierEntry Entry(string url, int depth) => new(new Uri(url), depth);

    private static async Task AssertJob(ICrawlFrontier frontier, CrawlJobStatus status, CrawlStatistics statistics)
    {
        var job = await frontier.GetJobAsync("job", Token);
        Ensure.Must((object?)(job)).NotBeNull();
        Ensure.Must(job.Status).Be(status);
        Ensure.Must(job.Statistics).Be(statistics);
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan duration) => now += duration;
    }
}
