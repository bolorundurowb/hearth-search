using HearthSearch.Core.Crawling;
using HearthSearch.Core.Indexing;
using HearthSearch.Crawling;
using HearthSearch.Infrastructure.Persistence;
using Lucene.Net.Index;
using Lucene.Net.Search;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace HearthSearch.Api;

internal static class CrawlManagementEndpoints
{
    internal static CrawlJobDefinition? Definition(BrowserEndpoints.CrawlInput input, IUrlNormalizer normalizer)
    {
        if (string.IsNullOrWhiteSpace(input.Seed) || input.Seed.Length > 2048 ||
            input.MaximumPages is < 1 or > 100000 || input.MaximumDepth is < 0 or > 20 ||
            input.IntervalHours is < 1 or > 8760 || input.Exclusions?.Length > 32 ||
            input.ExcludedHosts?.Length > 32 ||
            !Uri.TryCreate(input.Seed, UriKind.Absolute, out var raw) || raw.UserInfo.Length > 0 ||
            normalizer.Normalize(input.Seed) is not { } seed || seed.AbsoluteUri.Length > 2048)
            return null;

        var paths = input.Exclusions ?? [];
        if (paths.Any(path => string.IsNullOrEmpty(path) || path.Length > 256 || !path.StartsWith('/') ||
            path.Contains('?') || path.Contains('#') || path.Contains('\\') || path.Any(char.IsControl)))
            return null;
        var hosts = (input.ExcludedHosts ?? []).Select(host => host.Trim().TrimEnd('.')).ToArray();
        if (hosts.Any(host => host.Length is 0 or > 253 || Uri.CheckHostName(host) == UriHostNameType.Unknown))
            return null;
        var scope = new CrawlScope([seed.IdnHost], input.IncludeSubdomains, input.AllowExternal)
        {
            IntervalHours = input.IntervalHours,
            FirstVisit = input.NextVisit,
            ExcludedPaths = paths.Select(path => new Uri("https://example.org" + path).AbsolutePath).Distinct().ToArray(),
            ExcludedHosts = hosts.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        };
        return scope.Allows(seed) ? new([seed], scope, new(input.MaximumPages, input.MaximumDepth)) : null;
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
                progress.Job, progress.Due, progress.Visits, progress.LastVisit, progress.NextVisit, progress.Failures, searchable
            });
        });
        admin.MapPost("/crawl/preview", IResult (BrowserEndpoints.CrawlInput input, IUrlNormalizer normalizer) =>
        {
            if (Definition(input, normalizer) is not { } definition || input.Sample is not { Length: > 0 and <= 2048 } ||
                normalizer.Normalize(input.Sample) is not { } sample)
                return Results.BadRequest();
            return Results.Ok(new { matches = definition.Scope.Allows(sample) });
        });
        admin.MapPut("/crawl/{id}/schedule", async Task<IResult> (string id, BrowserEndpoints.CrawlInput input,
            AsyncCrawlFrontier frontier, IUrlNormalizer normalizer, DestinationValidator validator, CancellationToken token) =>
        {
            if (input.IntervalHours == null || Definition(input, normalizer) is not { } definition ||
                !(await validator.ValidateAsync(definition.Seeds[0], token)).IsAllowed)
                return Results.BadRequest();
            var job = await frontier.GetJobAsync(id, token);
            if (job == null) return Results.NotFound();
            if (job.Definition.Seeds[0] != definition.Seeds[0]) return Results.Conflict();
            var scope = definition.Scope with { AllowExternal = job.Definition.Scope.AllowExternal };
            return await frontier.EditAsync(id, scope, token) ? Results.NoContent() : Results.Conflict();
        });
        admin.MapPost("/crawl/{id}/pause", async Task<IResult> (string id, ICrawlFrontier frontier, CancellationToken token) =>
            await frontier.PauseJobAsync(id, token) ? Results.NoContent() : Results.Conflict());
        admin.MapPost("/crawl/{id}/resume", async Task<IResult> (string id, ICrawlFrontier frontier, CancellationToken token) =>
            await frontier.ResumeJobAsync(id, token) ? Results.NoContent() : Results.Conflict());
    }
}
