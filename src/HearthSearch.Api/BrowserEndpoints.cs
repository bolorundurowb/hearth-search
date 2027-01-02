using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Crawling;
using HearthSearch.Core.Diagnostics;
using HearthSearch.Core.Search;
using HearthSearch.Core.Persistence;
using HearthSearch.Crawling;
using HearthSearch.Search;
using HearthSearch.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace HearthSearch.Api;

public static class BrowserEndpoints
{
    public sealed record CrawlInput(string Seed, int? MaximumPages = null, int? MaximumDepth = null,
        int? IntervalHours = null, bool IncludeSubdomains = false, string[]? Exclusions = null,
        DateTimeOffset? NextVisit = null, string? Sample = null, bool AllowExternal = false,
        string[]? ExcludedHosts = null, string[]? Seeds = null);
    public sealed record LookupInput(string Url);
    public sealed record RemovalInput(string Url, string Id, long Version);
    [System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
    public sealed record DefaultsInput(int SitePages, int? SiteDepth, int OpenWebPages);
    [System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
    public sealed record ProviderInput(string Name, bool? Enabled);
    public sealed record IndexInput(string Action);
    public sealed record ClickInput(int Rank);

    private static string? DocumentUrl(string? value, IUrlNormalizer normalizer) =>
        value is { Length: > 0 and <= 2048 } && Uri.TryCreate(value, UriKind.Absolute, out var raw) &&
        raw.UserInfo.Length == 0 && normalizer.Normalize(value) is { AbsoluteUri.Length: <= 2048 } url
            ? url.AbsoluteUri : null;

    public static void MapBrowser(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<IOptions<BrowserOptions>>().Value;
        var providers = app.Services.GetRequiredService<ProviderSettings>();
        var search = app.Services.GetRequiredService<IOptions<SearchOptions>>().Value;
        var clicks = HearthSearchTelemetry.Meter.CreateCounter<long>("search.clicks");
        var analytics = app.Services.GetRequiredService<SearchAnalytics>();
        string version = typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        var revision = version.Split('+').Last();
        var source = "https://github.com/bolorundurowb/hearth-search/tree/" +
            (revision.Length is 40 or 64 && revision.All(Uri.IsHexDigit) ? revision : "master");

        app.UseWhen(context => !context.Request.Path.StartsWithSegments("/api"),
            branch => branch.UseResponseCompression());
        app.UseDefaultFiles();
        app.UseStaticFiles();
        var api = app.MapGroup("/api");
        api.MapGet("/settings", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var engines = providers.Current.Where(p => p.Enabled).Select(p => new
            {
                p.Engine.Name, web = true, images = p.Engine.Images != null, videos = p.Engine.Videos != null, p.Revision
            }).ToArray();
            return new
            {
                engines, gateway = engines.Length > 0 ? options.Gateway!.Authority : null,
                source, options.ClickMetrics, options.SearchAnalytics, search.MaximumQueryLength,
                defaultSafeSearch = search.DefaultSafeSearch,
                administration = options.AdminToken != null
            };
        });
        api.MapGet("/search", async Task<IResult> (string q, SearchRouter router, HttpContext context,
            CancellationToken token, string type = "web", string mode = "local",
            int page = 1, bool? safeSearch = null, string? language = null,
            string? domain = null, string? from = null, string? to = null) =>
        {
            if (string.IsNullOrWhiteSpace(q) || q.Length > search.MaximumQueryLength || language?.Length > 32 ||
                !TryName<SearchType>(type, out var kind) || !TryName<SearchMode>(mode, out var origin) ||
                page is < 1 or > 100 || (kind != SearchType.Web && page != 1))
                return Results.BadRequest();

            if (!TryDate(from, out var start) || !TryDate(to, out var end) || start > end ||
                (domain != null && (domain.Length > 253 || !System.Text.RegularExpressions.Regex.IsMatch(domain,
                    @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?(?:\.[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)*\z"))) ||
                (language != null && !System.Text.RegularExpressions.Regex.IsMatch(language, @"\A[A-Za-z]{2,8}(-[A-Za-z0-9]{1,8})*\z")) ||
                (origin != SearchMode.Local && (domain != null || from != null || to != null)))
                return Results.BadRequest();

            var filters = domain == null && start == null && end == null ? null :
                new SearchFilters(domain?.ToLowerInvariant(), start, end);
            string engine = context.Request.Headers["X-Hearth-Forward"].ToString();
            if (origin != SearchMode.Local)
            {
                string revision = context.Request.Headers["X-Hearth-Provider-Revision"].ToString();
                if (!providers.Current.Any(p => p.Enabled && p.Engine.Name == engine &&
                    p.Engine.For(kind) != null && p.Revision == revision))
                    return Results.StatusCode(403);
            }

            var (response, fallback) = await router.RouteAsync(new(q, kind, page, safeSearch ?? search.DefaultSafeSearch, language, Filters: filters), origin, engine, token);
            // Later pages belong to the same search.
            if (page == 1) analytics.RecordSearch(response.TookMs, response.Results.Count == 0);
            context.Response.Headers.CacheControl = "no-store";
            if (fallback) context.Response.Headers["X-Hearth-Fallback"] = "local";
            return Results.Ok(response);
        });
        api.MapGet("/autocomplete", async Task<IResult> (string q, ISearchService service, CancellationToken token,
            bool? safeSearch = null) => q.Length > search.MaximumQueryLength ? Results.BadRequest() :
            Results.Ok(await service.SuggestAsync(new(q, safeSearch ?? search.DefaultSafeSearch), token)));

        api.MapPost("/click", IResult (ClickInput input) =>
        {
            if (!options.ClickMetrics) return Results.NotFound();
            if (input.Rank is < 1 or > 1000) return Results.BadRequest();
            analytics.RecordClick(input.Rank <= 3);
            clicks.Add(1, new KeyValuePair<string, object?>("position", input.Rank <= 3 ? "top3" : "other"));
            return Results.NoContent();
        });

        api.MapGet("/index/status", (IndexWorker worker) => worker.Status);
        var admin = api.MapGroup("").AddEndpointFilter((context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            var auth = context.HttpContext.Request.Headers.Authorization.ToString();
            return options.AdminToken != null && CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(auth), Encoding.UTF8.GetBytes("Bearer " + options.AdminToken))
                ? next(context) : ValueTask.FromResult<object?>(Results.Unauthorized());
        });
        if (options.AdminToken != null) ReportEndpoints.Map(api, admin);
        object ProviderList(ILiveSearchProvider live) => new
        {
            options.AllowForwarding,
            gateway = options.AllowForwarding ? options.Gateway!.Authority : null,
            engines = providers.Current.Select(p => new
            {
                p.Engine.Name, p.Enabled, images = p.Engine.Images != null, videos = p.Engine.Videos != null,
                health = live.Health(p.Engine.Name)
            }).ToArray()
        };
        admin.MapGet("/providers", (ILiveSearchProvider live) => ProviderList(live));
        admin.MapPut("/providers", async Task<IResult> (ProviderInput input, ILiveSearchProvider live, CancellationToken token) =>
        {
            if (input.Enabled == null || string.IsNullOrWhiteSpace(input.Name)) return Results.BadRequest();
            if (!await providers.SetAsync(input.Name, input.Enabled.Value, token)) return Results.StatusCode(403);
            return Results.Ok(ProviderList(live));
        });
        admin.MapGet("/configuration", async (IOptions<CrawlingOptions> crawling, IOptions<DatabaseOptions> database,
            IOptions<IndexingOptions> indexing, AsyncCrawlFrontier frontier, CancellationToken token) =>
        {
            var crawl = crawling.Value;
            var index = indexing.Value;
            var db = database.Value;
            return new
            {
                defaults = await frontier.DefaultsAsync(token),
                search = new { search.PageSize, search.MaximumQueryLength, search.DefaultSafeSearch, search.DomainResultLimit },
                crawling = new
                {
                    crawl.MaximumPageBudget, crawl.GlobalFetchConcurrency, crawl.PerHostConcurrency,
                    crawl.PerHostMinimumDelay, crawl.MaximumResponseBytes, crawl.RequestTimeout,
                    crawl.MaximumRedirects, crawl.MaximumAttempts, crawl.RefreshInterval
                },
                providers = new
                {
                    options.AllowForwarding, engines = providers.Current.Where(p => p.Enabled).Select(p => p.Engine.Name),
                    options.TimeoutMs, options.LiveConcurrency
                },
                privacy = new { options.ClickMetrics, options.SearchAnalytics, options.AnalyticsRetentionDays },
                database = new { db.BatchSize, db.MaximumBatchBytes, db.FlushInterval, db.ReadWorkers, db.WriteWorkers, db.QueueCapacity },
                indexing = new { index.RefreshInterval, index.CommitInterval, index.PageRankInterval, index.MaximumUncommittedChanges }
            };
        });
        admin.MapPut("/configuration/defaults", async Task<IResult> (DefaultsInput input,
            IOptions<CrawlingOptions> crawling, AsyncCrawlFrontier frontier, CancellationToken token) =>
        {
            int maximum = crawling.Value.MaximumPageBudget;
            if (input.SitePages < 1 || input.SitePages > maximum || input.OpenWebPages < 1 ||
                input.OpenWebPages > maximum || input.SiteDepth is not (>= 0 and <= 20))
                return Results.BadRequest();
            return Results.Ok(await frontier.SetDefaultsAsync(new(input.SitePages, input.SiteDepth.Value, input.OpenWebPages), token));
        });
        admin.MapDelete("/configuration/defaults", (AsyncCrawlFrontier frontier, CancellationToken token) =>
            frontier.SetDefaultsAsync(null, token));
        AnalyticsEndpoints.Map(admin, options);
        CrawlManagementEndpoints.Map(admin);
        admin.MapPost("/crawl", async Task<IResult> (CrawlInput input, AsyncCrawlFrontier frontier,
            IUrlNormalizer normalizer, DestinationValidator validator, IOptions<CrawlingOptions> crawling, CancellationToken token) =>
        {
            var defaults = await frontier.DefaultsAsync(token);
            input = input with
            {
                MaximumPages = input.MaximumPages ?? (input.AllowExternal ? defaults.OpenWebPages : defaults.SitePages),
                MaximumDepth = input.MaximumDepth ?? (input.AllowExternal ? null : defaults.SiteDepth)
            };
            if (CrawlManagementEndpoints.Definition(input, normalizer, crawling.Value) is not { } definition)
                return Results.BadRequest();
            foreach (var seed in definition.Seeds)
                if (!(await validator.ValidateAsync(seed, token)).IsAllowed)
                    return Results.BadRequest();
            string id = Guid.NewGuid().ToString("N");
            var job = await frontier.CreateJobAsync(id, definition, token);
            if (job.Id != id) return Results.Ok(job);
            return Results.Accepted("/api/crawl/" + job.Id, job);
        });
        admin.MapGet("/crawl/{id}", async Task<IResult> (string id, ICrawlFrontier frontier, CancellationToken token) =>
            await frontier.GetJobAsync(id, token) is { } job ? Results.Ok(job) : Results.NotFound());
        admin.MapPost("/crawl/{id}/cancel", async Task<IResult> (string id, ICrawlFrontier frontier, CancellationToken token) =>
            await frontier.CancelJobAsync(id, token) ? Results.NoContent() : Results.Conflict());
        admin.MapPost("/index/inspect", async Task<IResult> (LookupInput input, IUrlNormalizer normalizer,
            IAsyncDocumentStorage storage, CancellationToken token) =>
        {
            if (DocumentUrl(input.Url, normalizer) is not { } url) return Results.BadRequest();
            var document = await storage.InspectAsync(url, token);
            if (document == null) return Results.NotFound();
            var title = string.Concat(document.Title.Where(c => !char.IsControl(c) &&
                char.GetUnicodeCategory(c) != UnicodeCategory.Format && c is not ('<' or '>')));
            return Results.Ok(new { url, document.Id, title, version = document.Version.ToString(CultureInfo.InvariantCulture),
                document.FetchedAt, document.UpdatedAt });
        });
        admin.MapPost("/index/remove", async Task<IResult> (RemovalInput input, IUrlNormalizer normalizer,
            IAsyncDocumentStorage storage, IndexWorker worker, CancellationToken token) =>
        {
            if (DocumentUrl(input.Url, normalizer) is not { } url || input.Id is not { Length: > 0 and <= 256 } ||
                input.Version < 1 || input.Version == long.MaxValue) return Results.BadRequest();
            if (!await storage.RemoveAsync(url, input.Id, input.Version, token)) return Results.Conflict();
            worker.RequestRefresh();
            return Results.Accepted("/api/index/status");
        });
        admin.MapPost("/index", async Task<IResult> (IndexInput input, IndexWorker worker, LuceneSearcherSource index, CancellationToken token) =>
        {
            if (input.Action == "refresh") worker.RequestRefresh();
            else if (input.Action == "rebuild")
            {
                if (worker.Status.Rebuilding || File.Exists(index.RequestPath)) return Results.Conflict();
                await File.WriteAllTextAsync(index.RequestPath, "", token);
            }
            else return Results.BadRequest();
            return Results.Accepted("/api/index/status");
        });
    }

    private static bool TryDate(string? value, out DateOnly? date)
    {
        date = null;
        if (value is null) return true;
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return false;
        date = parsed;
        return true;
    }

    private static bool TryName<T>(string name, out T value) where T : struct, Enum =>
        Enum.TryParse(name, true, out value) && string.Equals(Enum.GetName(value), name, StringComparison.OrdinalIgnoreCase);
}
