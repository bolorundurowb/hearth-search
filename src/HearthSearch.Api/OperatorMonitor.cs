using HearthSearch.Core.Configuration;
using HearthSearch.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HearthSearch.Api;

public sealed class OperatorMonitor(OperatorJournal journal, IOptions<BrowserOptions> configuration,
    TimeProvider clock, ILogger<OperatorMonitor> logger) : BackgroundService
{
    private readonly BrowserOptions options = configuration.Value;
    private int rebuildFailures;

    internal void Map(RouteGroupBuilder admin)
    {
        admin.AddEndpointFilter(AuditAsync);
        admin.MapGet("/operations", async (CancellationToken token, bool summary = false) =>
        {
            var report = await journal.ReadAsync(token, summary);
            return new
            {
                report.Alerts, report.Audit, options.AuditRetentionDays, options.CrawlFailureThreshold,
                options.IndexLagThreshold, options.RebuildFailureThreshold
            };
        });
        admin.MapPost("/alerts/{id:guid}/acknowledge", async Task<IResult> (Guid id, CancellationToken token) =>
            await journal.AcknowledgeAsync(id.ToString("N"), token) ? Results.NoContent() : Results.Conflict());
    }

    private async ValueTask<object?> AuditAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var method = http.Request.Method;
        if (HttpMethods.IsGet(method)) return await next(context);

        // Only use server-defined route templates and fixed labels, never request paths or payloads.
        string? route = (http.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
        string? action = route switch
        {
            "/api/index/inspect" or "/api/crawl/preview" => null,
            "/api/index" => context.Arguments.OfType<BrowserEndpoints.IndexInput>().FirstOrDefault()?.Action switch
            {
                "rebuild" => "Rebuild index", "refresh" => "Refresh index", _ => "Index request"
            },
            "/api/providers" => context.Arguments.OfType<BrowserEndpoints.ProviderInput>().FirstOrDefault()?.Enabled switch
            {
                true => "Enable provider", false => "Disable provider", _ => "Change provider"
            },
            "/api/configuration/defaults" => HttpMethods.IsDelete(method) ? "Reset crawl defaults" : "Save crawl defaults",
            "/api/index/remove" => "Remove page",
            "/api/analytics" => "Delete analytics",
            "/api/crawl" => "Start crawl",
            "/api/crawl/{id}/schedule" => "Edit schedule",
            "/api/crawl/{id}/pause" => "Pause crawl",
            "/api/crawl/{id}/resume" => "Resume crawl",
            "/api/crawl/{id}/cancel" => "Cancel crawl",
            "/api/reports/{id:guid}/resolve" => "Resolve report",
            "/api/reports/{id:guid}" => "Delete report",
            "/api/sessions/{name}" => "Revoke sessions",
            "/api/alerts/{id:guid}/acknowledge" => "Acknowledge alert",
            _ => "Administrative change"
        };
        if (action == null) return await next(context);

        // Reserve a durable entry before allowing the change. A crash leaves the outcome pending.
        var actor = http.Items[BrowserSessions.ActorKey] as string ?? "Administrator token";
        var id = await journal.BeginAsync(actor, action, http.RequestAborted);
        string outcome = "Failed";
        try
        {
            var result = await next(context);
            outcome = (result as IStatusCodeHttpResult)?.StatusCode switch
            {
                >= 500 => "Failed", >= 400 => "Rejected", 202 => "Accepted", _ => "Succeeded"
            };
            return result;
        }
        catch (OperationCanceledException)
        {
            outcome = "Interrupted";
            throw;
        }
        finally
        {
            try { await journal.FinishAsync(id, outcome); }
            catch (Exception error)
            {
                logger.LogError(error, "Could not finalise audit entry {AuditId} for {Action} with outcome {Outcome}", id, action, outcome);
            }
        }
    }

    internal async Task RebuildAsync(bool success)
    {
        rebuildFailures = success ? 0 : rebuildFailures + 1;
        if (!success && rebuildFailures < options.RebuildFailureThreshold) return;
        try { await ObserveAsync("Rebuild", !success, CancellationToken.None); }
        catch (Exception error) { logger.LogError(error, "Could not record rebuild status"); }
    }

    private async Task ObserveAsync(string kind, bool failing, CancellationToken token)
    {
        if (!await journal.ObserveAsync(kind, failing, token)) return;
        if (failing) logger.LogWarning("Operator alert opened for {Condition}", kind);
        else logger.LogInformation("Operator alert recovered for {Condition}", kind);
    }

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10), clock);
        var cleanup = DateTimeOffset.MinValue;
        do
        {
            try
            {
                var sample = await journal.SampleAsync(token);
                await ObserveAsync("Crawl", sample.Crawl, token);
                await ObserveAsync("Index lag", sample.Lag, token);
                if (clock.GetUtcNow() >= cleanup)
                {
                    await journal.ExpireAsync(token);
                    cleanup = clock.GetUtcNow().AddMinutes(1);
                }
            }
            catch (Exception error) when (!token.IsCancellationRequested)
            {
                logger.LogError(error, "Could not update operator alerts");
            }
        } while (await timer.WaitForNextTickAsync(token));
    }
}
