using HearthSearch.Core.Configuration;
using HearthSearch.Core.Crawling;
using HearthSearch.Core.Indexing;
using HearthSearch.Crawling;
using HearthSearch.Infrastructure.Persistence;
using Lucene.Net.Index;
using Lucene.Net.Search;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace HearthSearch.Api;

internal static class CrawlManagementEndpoints
{
    internal static CrawlJobDefinition? Definition(BrowserEndpoints.CrawlInput input, IUrlNormalizer normalizer,
        CrawlingOptions options)
    {
        var site = new CrawlLimits();
        // The page budget ends a public-web crawl, so its default has no depth limit.
        int pages = input.MaximumPages ??
            (input.AllowExternal ? options.OpenWebPageBudget : Math.Min(site.MaximumPages, options.MaximumPageBudget));
        int? depth = input.MaximumDepth ?? (input.AllowExternal ? null : site.MaximumDepth);
        var requested = new[] { input.Seed }.Concat(input.Seeds ?? []).Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
        if (requested.Length is 0 or > 32 ||
            pages < 1 || pages > options.MaximumPageBudget || input.MaximumDepth is < 0 or > 20 ||
            input.IntervalHours is < 1 or > 8760 || input.Exclusions?.Length > 32 ||
            input.ExcludedHosts?.Length > 32)
            return null;

        var seeds = new List<Uri>();
        foreach (string value in requested)
        {
            if (value.Length > 2048 || !Uri.TryCreate(value, UriKind.Absolute, out var raw) || raw.UserInfo.Length > 0 ||
                normalizer.Normalize(value) is not { } seed || seed.AbsoluteUri.Length > 2048)
                return null;
            if (seeds.All(existing => existing != seed))
                seeds.Add(seed);
        }

        var paths = input.Exclusions ?? [];
        if (paths.Any(path => string.IsNullOrEmpty(path) || path.Length > 256 || !path.StartsWith('/') ||
            path.Contains('?') || path.Contains('#') || path.Contains('\\') || path.Any(char.IsControl)))
            return null;
        var hosts = (input.ExcludedHosts ?? []).Select(host => host.Trim().TrimEnd('.')).ToArray();
        if (hosts.Any(host => host.Length is 0 or > 253 || Uri.CheckHostName(host) == UriHostNameType.Unknown))
            return null;
        var scope = new CrawlScope(seeds.Select(seed => seed.IdnHost).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            input.IncludeSubdomains, input.AllowExternal)
        {
            IntervalHours = input.IntervalHours,
            FirstVisit = input.NextVisit,
            ExcludedPaths = paths.Select(path => new Uri("https://example.org" + path).AbsolutePath).Distinct().ToArray(),
            ExcludedHosts = hosts.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        };
        return seeds.All(scope.Allows) ? new(seeds, scope, new(pages, depth)) : null;
    }

    internal static void Map(RouteGroupBuilder admin)
    {
        admin.MapGet("/crawl", async Task<IResult> (AsyncCrawlFrontier frontier, IndexWorker worker,
            LuceneSearcherSource source, HealthCheckService health, TimeProvider clock, CancellationToken token,
            string site = "", string state = "", int page = 1) =>
        {
            if (page is < 1 or > 100000 || site.Length > 253 || site.Contains('%') || site.Contains('_') ||
                (site.Length > 0 && Uri.CheckHostName(site) == UriHostNameType.Unknown) ||
                state is not ("" or "running" or "paused" or "completed" or "cancelled"))
                return Results.BadRequest();

            var data = await frontier.JobsAsync(site.ToLowerInvariant(), state, page, token);
            var readiness = await health.CheckHealthAsync(token);
            return Results.Ok(new
            {
                data.Jobs, data.More, data.Active, data.Failures, page,
                ready = readiness.Status == HealthStatus.Healthy,
                documents = source.Search((searcher, _) => searcher.IndexReader.NumDocs, token),
                index = worker.Status, sampled = clock.GetUtcNow()
            });
        });
        admin.MapGet("/crawl/{id}/progress", async Task<IResult> (string id, AsyncCrawlFrontier frontier,
            LuceneSearcherSource source, CancellationToken token) =>
        {
            var progress = await frontier.ProgressAsync(id, token);
            if (progress == null) return Results.NotFound();
            bool searchable = progress.FirstDocument is { } document && source.Search((searcher, _) =>
                searcher.Search(new TermQuery(new Term(IndexFields.Id, document)), 1).TotalHits > 0, token);
            return Results.Ok(new
            {
                progress.Job, progress.Due, progress.Visits, progress.LastVisit, progress.NextVisit, progress.Failures, searchable,
                progress.HostCount, progress.Hosts
            });
        });
        admin.MapPost("/crawl/preview", IResult (BrowserEndpoints.CrawlInput input, IUrlNormalizer normalizer,
            IOptions<CrawlingOptions> crawling) =>
        {
            if (Definition(input, normalizer, crawling.Value) is not { } definition || input.Sample is not { Length: > 0 and <= 2048 } ||
                normalizer.Normalize(input.Sample) is not { } sample)
                return Results.BadRequest();
            return Results.Ok(new { matches = definition.Scope.Allows(sample) });
        });
        admin.MapPut("/crawl/{id}/schedule", async Task<IResult> (string id, BrowserEndpoints.CrawlInput input,
            AsyncCrawlFrontier frontier, IUrlNormalizer normalizer, DestinationValidator validator,
            IOptions<CrawlingOptions> crawling, CancellationToken token) =>
        {
            var job = await frontier.GetJobAsync(id, token);
            if (job == null) return Results.NotFound();
            // The stored limits cannot change, so a lower configured maximum must not block a schedule edit.
            var stored = input with
            {
                MaximumPages = null,
                MaximumDepth = null,
                Seed = job.Definition.Seeds[0].AbsoluteUri,
                Seeds = job.Definition.Seeds.Select(seed => seed.AbsoluteUri).ToArray()
            };
            if (input.IntervalHours == null || Definition(stored, normalizer, crawling.Value) is not { } definition ||
                !(await validator.ValidateAsync(definition.Seeds[0], token)).IsAllowed)
                return Results.BadRequest();
            if (!string.IsNullOrWhiteSpace(input.Seed) &&
                normalizer.Normalize(input.Seed) is { } requested && requested != job.Definition.Seeds[0])
                return Results.Conflict();
            var scope = definition.Scope with
            {
                AllowExternal = job.Definition.Scope.AllowExternal,
                AllowedHosts = job.Definition.Scope.AllowedHosts
            };
            return await frontier.EditAsync(id, scope, token) ? Results.NoContent() : Results.Conflict();
        });
        admin.MapPost("/crawl/{id}/pause", async Task<IResult> (string id, ICrawlFrontier frontier, CancellationToken token) =>
            await frontier.PauseJobAsync(id, token) ? Results.NoContent() : Results.Conflict());
        admin.MapPost("/crawl/{id}/resume", async Task<IResult> (string id, ICrawlFrontier frontier, CancellationToken token) =>
            await frontier.ResumeJobAsync(id, token) ? Results.NoContent() : Results.Conflict());
    }
}
