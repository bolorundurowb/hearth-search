using System.Net;
using System.Net.Http.Headers;
using System.Text;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Crawling;
using HearthSearch.Crawling;
using Xunit;
using OmniAssert;

namespace HearthSearch.UnitTests;

public sealed class CrawlFetchingTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("http://127.0.0.1/secret")]
    [InlineData("http://10.0.0.5/internal")]
    [InlineData("http://172.16.1.1/internal")]
    [InlineData("http://192.168.1.10/internal")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://[::ffff:127.0.0.1]/")]
    [InlineData("ftp://example.org/file")]
    [InlineData("https://user:pass@example.org/")]
    public async Task DestinationValidatorBlocksRestrictedAndUnsupportedTargets(string rawUrl)
    {
        var validator = new DestinationValidator(new CrawlingOptions(), new StubDnsResolver(IPAddress.Parse("93.184.216.34")));

        var result = await validator.ValidateAsync(new Uri(rawUrl), Token);

        Ensure.Must(result.IsAllowed).BeFalse();
    }

    [Fact]
    public async Task DestinationValidatorAllowsExplicitlyAllowlistedInternalHost()
    {
        var options = new CrawlingOptions { AllowedInternalHosts = ["intranet.local"] };
        var validator = new DestinationValidator(options, new StubDnsResolver(IPAddress.Parse("10.1.2.3")));

        var allowed = await validator.ValidateAsync(new Uri("http://intranet.local/docs"), Token);
        var blocked = await validator.ValidateAsync(new Uri("http://other.local/docs"), Token);

        Ensure.Must(allowed.IsAllowed).BeTrue();
        Ensure.Must(blocked.IsAllowed).BeFalse();
    }

    [Fact]
    public void RobotsRulesMatchSpecificAgentWildcardsAndLongestRule()
    {
        const string robots = """
            User-agent: *
            Disallow: /private/
            Crawl-delay: 2

            User-agent: HearthSearchBot
            Disallow: /admin/
            Allow: /admin/public$
            Disallow: /*.pdf$
            Crawl-delay: 1.5
            """;

        var rules = RobotsRules.Parse(robots, "HearthSearchBot/1.0 (+https://example.org)");

        Ensure.Must(rules.CrawlDelay).Be(TimeSpan.FromSeconds(1.5));
        Ensure.Must(rules.Evaluate(new Uri("https://example.org/private/page")).IsAllowed).BeTrue();
        Ensure.Must(rules.Evaluate(new Uri("https://example.org/admin/secret")).IsAllowed).BeFalse();
        Ensure.Must(rules.Evaluate(new Uri("https://example.org/admin/public")).IsAllowed).BeTrue();
        Ensure.Must(rules.Evaluate(new Uri("https://example.org/admin/public/extra")).IsAllowed).BeFalse();
        Ensure.Must(rules.Evaluate(new Uri("https://example.org/docs/manual.pdf")).IsAllowed).BeFalse();
        Ensure.Must(rules.Evaluate(new Uri("https://example.org/docs/manual.html")).IsAllowed).BeTrue();
    }

    [Fact]
    public async Task FetcherSendsConditionalHeadersAndHandlesNotModified()
    {
        string? seenEtag = null;
        DateTimeOffset? seenModifiedSince = null;
        var handler = new StubHttpHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/robots.txt")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            seenEtag = request.Headers.IfNoneMatch.ToString();
            seenModifiedSince = request.Headers.IfModifiedSince;
            var response = new HttpResponseMessage(HttpStatusCode.NotModified);
            response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            return response;
        });

        using var fetcher = CreateFetcher(handler);
        var since = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var result = await fetcher.Fetcher.FetchAsync(
            new FetchRequest(new Uri("https://example.org/page"), ETag: "\"v1\"", IfModifiedSince: since),
            Token);

        Ensure.Must(result.Outcome).Be(FetchOutcome.NotModified);
        Ensure.Must(result.StatusCode).Be(304);
        Ensure.Must(seenEtag).Be("\"v1\"");
        Ensure.Must(seenModifiedSince).Be(since);
    }

    [Fact]
    public async Task FetcherBlocksRedirectsOutsideScopeOrToPrivateAddresses()
    {
        var handler = new StubHttpHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/robots.txt")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.RequestUri.AbsolutePath == "/to-external")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://outside.org/landing");
                return redirect;
            }

            if (request.RequestUri.AbsolutePath == "/to-private")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("http://127.0.0.1/admin");
                return redirect;
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        });

        using var fetcher = CreateFetcher(handler);
        var scope = new CrawlScope(["example.org"]);

        var external = await fetcher.Fetcher.FetchAsync(
            new FetchRequest(new Uri("https://example.org/to-external"), Scope: scope), Token);
        var privateRedirect = await fetcher.Fetcher.FetchAsync(
            new FetchRequest(new Uri("https://example.org/to-private")), Token);

        Ensure.Must(external.Outcome).Be(FetchOutcome.BlockedByPolicy);
        Ensure.Must(privateRedirect.Outcome).Be(FetchOutcome.BlockedByPolicy);
    }

    [Fact]
    public async Task FetcherBlocksRedirectsOntoExcludedHosts()
    {
        var handler = new StubHttpHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/robots.txt")
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (request.RequestUri.AbsolutePath == "/to-external")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://blocked.test/landing");
                return redirect;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        });

        using var fetcher = CreateFetcher(handler);
        var scope = new CrawlScope(["example.org"], AllowExternal: true) { ExcludedHosts = ["blocked.test"] };
        var result = await fetcher.Fetcher.FetchAsync(
            new FetchRequest(new Uri("https://example.org/to-external"), Scope: scope), Token);

        Ensure.Must(result.Outcome).Be(FetchOutcome.BlockedByPolicy);
    }

    [Fact]
    public async Task FetcherFollowsPublicRedirectsWhenExternalHostsAreAllowed()
    {
        var handler = new StubHttpHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/robots.txt")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.RequestUri.AbsolutePath == "/to-external")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://outside.org/landing");
                return redirect;
            }

            if (request.RequestUri.AbsolutePath == "/to-private")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("http://127.0.0.1/admin");
                return redirect;
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        });

        using var fetcher = CreateFetcher(handler);
        var scope = new CrawlScope(["example.org"], AllowExternal: true);

        var external = await fetcher.Fetcher.FetchAsync(
            new FetchRequest(new Uri("https://example.org/to-external"), Scope: scope), Token);
        var privateRedirect = await fetcher.Fetcher.FetchAsync(
            new FetchRequest(new Uri("https://example.org/to-private"), Scope: scope), Token);

        Ensure.Must(external.Outcome).Be(FetchOutcome.Ok);
        Ensure.Must(external.FinalUrl).Be(new Uri("https://outside.org/landing"));
        Ensure.Must(privateRedirect.Outcome).Be(FetchOutcome.BlockedByPolicy);
    }

    [Fact]
    public async Task FetcherEnforcesRedirectLimitAndResponseSizeLimit()
    {
        var handler = new StubHttpHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/robots.txt")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.RequestUri.AbsolutePath == "/loop")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                redirect.Headers.Location = new Uri("https://example.org/loop");
                return redirect;
            }

            if (request.RequestUri.AbsolutePath == "/huge")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Encoding.UTF8.GetBytes(new string('x', 200))),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        });

        var options = new CrawlingOptions
        {
            MaximumRedirects = 2,
            MaximumResponseBytes = 100,
            PerHostMinimumDelay = TimeSpan.Zero,
        };
        using var fetcher = CreateFetcher(handler, options);

        var loop = await fetcher.Fetcher.FetchAsync(new FetchRequest(new Uri("https://example.org/loop")), Token);
        var huge = await fetcher.Fetcher.FetchAsync(new FetchRequest(new Uri("https://example.org/huge")), Token);

        Ensure.Must(loop.Outcome).Be(FetchOutcome.TooManyRedirects);
        Ensure.Must(huge.Outcome).Be(FetchOutcome.TooLarge);
    }

    [Fact]
    public async Task FetcherParsesRetryAfterAndRespectsRobotsDisallows()
    {
        var handler = new StubHttpHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/robots.txt")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("User-agent: *\nDisallow: /blocked/\n"),
                };
            }

            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(45));
            return response;
        });

        using var fetcher = CreateFetcher(handler);

        var blocked = await fetcher.Fetcher.FetchAsync(new FetchRequest(new Uri("https://example.org/blocked/a")), Token);
        var limited = await fetcher.Fetcher.FetchAsync(new FetchRequest(new Uri("https://example.org/allowed")), Token);

        Ensure.Must(blocked.Outcome).Be(FetchOutcome.BlockedByRobots);
        Ensure.Must(limited.Outcome).Be(FetchOutcome.RateLimited);
        Ensure.Must(limited.RetryAfter).Be(TimeSpan.FromSeconds(45));
    }

    [Fact]
    public async Task RobotsRulesStayBoundedAsHostsGrow()
    {
        var requests = new Dictionary<string, int>();
        using var client = new HttpClient(new StubHttpHandler(request =>
        {
            string host = request.RequestUri!.Host;
            requests[host] = requests.GetValueOrDefault(host) + 1;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("User-agent: *\nDisallow: /blocked\nCrawl-delay: 7\n"),
            };
        }));
        var time = new SteppingTimeProvider();
        var robots = new RobotsPolicy(client, new CrawlingOptions(), time);

        for (int i = 0; i <= 10_000; i++)
            await robots.EvaluateAsync(new Uri($"https://h{i}.test/"), Token);
        var evicted = await robots.EvaluateAsync(new Uri("https://h0.test/blocked"), Token);
        var kept = await robots.EvaluateAsync(new Uri("https://h10000.test/blocked"), Token);

        Ensure.Must(requests["h0.test"]).Be(2);
        Ensure.Must(requests["h10000.test"]).Be(1);
        foreach (var decision in new[] { evicted, kept })
        {
            Ensure.Must(decision.IsAllowed).BeFalse();
            Ensure.Must(decision.CrawlDelay).Be(TimeSpan.FromSeconds(7));
        }
    }

    [Fact]
    public async Task FetcherPropagatesCancellation()
    {
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var fetcher = CreateFetcher(handler);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Ensure.ThrowsAsync<OperationCanceledException>(() => fetcher.Fetcher.FetchAsync(new FetchRequest(new Uri("https://example.org/")), cts.Token));
    }

    private static FetcherFixture CreateFetcher(HttpMessageHandler handler, CrawlingOptions? options = null)
    {
        var resolved = options ?? new CrawlingOptions { PerHostMinimumDelay = TimeSpan.Zero };
        var client = new HttpClient(handler);
        var validator = new DestinationValidator(resolved, new StubDnsResolver(IPAddress.Parse("93.184.216.34")));
        var robots = new RobotsPolicy(client, resolved, TimeProvider.System);
        var limiter = new HostRateLimiter(resolved, TimeProvider.System);
        var fetcher = new CrawlHttpFetcher(client, resolved, validator, robots, limiter, TimeProvider.System);
        return new FetcherFixture(client, limiter, fetcher);
    }

    private sealed class FetcherFixture(HttpClient client, HostRateLimiter limiter, CrawlHttpFetcher fetcher) : IDisposable
    {
        public CrawlHttpFetcher Fetcher { get; } = fetcher;

        public void Dispose()
        {
            client.Dispose();
            limiter.Dispose();
        }
    }

    private sealed class SteppingTimeProvider : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => now += TimeSpan.FromMilliseconds(1);
    }

    private sealed class StubDnsResolver(params IPAddress[] addresses) : IDnsResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) =>
            Task.FromResult(addresses);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(responder(request));
        }
    }
}
