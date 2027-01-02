using HearthSearch.Core.Configuration;
using HearthSearch.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HearthSearch.Api;

internal static class AnalyticsEndpoints
{
    public static void Map(RouteGroupBuilder admin, BrowserOptions options)
    {
        admin.MapGet("/analytics", async Task<IResult> (SearchAnalytics analytics, CancellationToken token, int days = 7) =>
        {
            if (days is < 1 or > BrowserOptions.MaximumAnalyticsRetentionDays) return Results.BadRequest();
            var report = await analytics.ReadAsync(days, token);
            return Results.Ok(new
            {
                enabled = options.SearchAnalytics, options.ClickMetrics,
                retentionDays = options.AnalyticsRetentionDays, report.Total, report.Days
            });
        });
        admin.MapDelete("/analytics", async Task<IResult> (SearchAnalytics analytics, CancellationToken token) =>
        {
            await analytics.DeleteAsync(token);
            return Results.NoContent();
        });
    }
}

/// <summary>Saves totals every minute and at shutdown. It also expires old days after collection is turned off.</summary>
internal sealed class AnalyticsWorker(SearchAnalytics analytics, TimeProvider clock, ILogger<AnalyticsWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        try
        {
            do await SaveAsync(stoppingToken);
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await SaveAsync(cancellationToken);
    }

    private async Task SaveAsync(CancellationToken token)
    {
        try { await analytics.FlushAsync(token); }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            logger.LogError(error, "Could not save search analytics");
        }
        catch (OperationCanceledException) { }
    }
}
