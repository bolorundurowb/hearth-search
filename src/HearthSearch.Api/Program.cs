using HearthSearch.Core.Configuration;
using HearthSearch.Core.Diagnostics;
using HearthSearch.Core.Persistence;
using HearthSearch.Infrastructure.Persistence;
using HearthSearch.Indexing.Lucene;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace HearthSearch.Api;

public static class Program
{
    public static void Main(string[] args) => BuildApplication(args).Run();

    public static WebApplication BuildApplication(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        AddStructuredLogging(builder);
        AddApplicationOptions(builder);
        AddTelemetry(builder);
        builder.Services.AddHostedService<DatabaseInitialization>();
        builder.Services.AddSingleton<IAsyncDocumentStorage>(services =>
            new AsyncDocumentStorage(services.GetRequiredService<IOptions<DatabaseOptions>>().Value));
        builder.Services.AddSingleton<LuceneIndex>(services =>
            new LuceneIndex(services.GetRequiredService<IOptions<IndexingOptions>>().Value));
        builder.Services.AddHealthChecks();

        var app = builder.Build();

        // Liveness reports only that the process is running. Dependency checks
        // registered later belong to readiness, so a failing dependency does
        // not cause the process to be restarted.
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
        app.MapHealthChecks("/health/ready");

        app.Logger.LogInformation(
            "Hearth Search is starting in the {Environment} environment.",
            app.Environment.EnvironmentName);

        return app;
    }

    private static void AddStructuredLogging(WebApplicationBuilder builder)
    {
        builder.Logging.ClearProviders();
        builder.Logging.AddJsonConsole(options => options.IncludeScopes = true);
    }

    private static void AddApplicationOptions(WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<IValidateOptions<DatabaseOptions>, ValidatableOptionsValidator<DatabaseOptions>>();
        builder.Services.AddSingleton<IValidateOptions<IndexingOptions>, ValidatableOptionsValidator<IndexingOptions>>();
        builder.Services.AddSingleton<IValidateOptions<CrawlingOptions>, ValidatableOptionsValidator<CrawlingOptions>>();
        builder.Services.AddSingleton<IValidateOptions<SearchOptions>, ValidatableOptionsValidator<SearchOptions>>();
        builder.Services.AddSingleton<IValidateOptions<TelemetryOptions>, ValidatableOptionsValidator<TelemetryOptions>>();

        builder.Services.AddOptions<DatabaseOptions>()
            .Bind(builder.Configuration.GetSection(DatabaseOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddOptions<IndexingOptions>()
            .Bind(builder.Configuration.GetSection(IndexingOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddOptions<CrawlingOptions>()
            .Bind(builder.Configuration.GetSection(CrawlingOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddOptions<SearchOptions>()
            .Bind(builder.Configuration.GetSection(SearchOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddOptions<TelemetryOptions>()
            .Bind(builder.Configuration.GetSection(TelemetryOptions.SectionName))
            .ValidateOnStart();
    }

    private static void AddTelemetry(WebApplicationBuilder builder)
    {
        // Read the same section that is bound to TelemetryOptions so that
        // the exporters can be configured before the host is built. Invalid
        // values are rejected by options validation when the host starts.
        var telemetry = builder.Configuration.GetSection(TelemetryOptions.SectionName).Get<TelemetryOptions>()
            ?? new TelemetryOptions();
        var serviceName = string.IsNullOrWhiteSpace(telemetry.ServiceName)
            ? new TelemetryOptions().ServiceName
            : telemetry.ServiceName;
        Uri? otlpEndpoint = null;
        if (Uri.TryCreate(telemetry.OtlpEndpoint, UriKind.Absolute, out var endpoint) &&
            (endpoint.Scheme == Uri.UriSchemeHttp || endpoint.Scheme == Uri.UriSchemeHttps))
        {
            otlpEndpoint = endpoint;
        }

        var sampleRatio = double.IsFinite(telemetry.SampleRatio) && telemetry.SampleRatio is >= 0.0 and <= 1.0
            ? telemetry.SampleRatio
            : 1.0;

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName))
            .WithTracing(tracing =>
            {
                tracing.AddSource(HearthSearchTelemetry.ActivitySourceName);
                tracing.AddAspNetCoreInstrumentation();
                tracing.AddHttpClientInstrumentation();
                tracing.SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(sampleRatio)));
                if (otlpEndpoint is not null)
                {
                    tracing.AddOtlpExporter(options => options.Endpoint = otlpEndpoint);
                }
            })
            .WithMetrics(metrics =>
            {
                metrics.AddMeter(HearthSearchTelemetry.MeterName);
                metrics.AddAspNetCoreInstrumentation();
                metrics.AddHttpClientInstrumentation();
                if (otlpEndpoint is not null)
                {
                    metrics.AddOtlpExporter(options => options.Endpoint = otlpEndpoint);
                }
            });
    }
}
