using HearthSearch.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HearthSearch.Api;

internal static class ReportEndpoints
{
    public sealed record Submission(string Url, string Category, string? Comment);

    public static void Map(RouteGroupBuilder api, RouteGroupBuilder admin)
    {
        api.MapPost("/reports", async Task<IResult> (Submission input, ReportStore store, CancellationToken token) =>
        {
            if (input.Category is not ("irrelevant" or "broken" or "unsafe") || input.Comment?.Length > 500 ||
                input.Url is not { Length: <= 2048 } || !Uri.TryCreate(input.Url, UriKind.Absolute, out var url) ||
                url.Scheme is not ("http" or "https") || url.UserInfo.Length != 0 ||
                url.Query.Length != 0 || url.Fragment.Length != 0 || url.AbsoluteUri.Length > 2048)
                return Results.BadRequest();
            return await store.SubmitAsync(url.AbsoluteUri, input.Category, input.Comment?.Trim() ?? "", token)
                ? Results.NoContent() : Results.StatusCode(429);
        }).WithMetadata(new RequestSizeLimitAttribute(8192)).RequireRateLimiting("reports");

        admin.MapGet("/reports", (ReportStore store, HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return store.ListAsync(token);
        });
        admin.MapPost("/reports/{id:guid}/resolve", (Guid id, ReportStore store, CancellationToken token) =>
            store.ModerateAsync(id.ToString("N"), false, token));
        admin.MapDelete("/reports/{id:guid}", (Guid id, ReportStore store, CancellationToken token) =>
            store.ModerateAsync(id.ToString("N"), true, token));
    }
}

internal sealed class ReportRetention(ReportStore store, ILogger<ReportRetention> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await store.PurgeAsync(stoppingToken); }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(error, "Could not expire result reports");
            }
        }
    }
}
