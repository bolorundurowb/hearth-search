using HearthSearch.Core.Configuration;
using HearthSearch.Core.Crawling;
using HearthSearch.Core.Diagnostics;
using HearthSearch.Core.Indexing;
using HearthSearch.Core.Persistence;
using HearthSearch.Core.Search;
using HearthSearch.Crawling;
using HearthSearch.Infrastructure.Persistence;
using HearthSearch.Infrastructure;
using HearthSearch.Search;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.RateLimiting;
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

    public static WebApplication BuildApplication(string[] args, TimeProvider? clock = null)
    {
        var builder = WebApplication.CreateBuilder(args);

        AddStructuredLogging(builder);
        AddApplicationOptions(builder);
        AddTelemetry(builder);
        builder.Services.AddSingleton<IValidateOptions<BrowserOptions>, ValidatableOptionsValidator<BrowserOptions>>();
        builder.Services.AddOptions<BrowserOptions>().Bind(builder.Configuration.GetSection("Browser")).ValidateOnStart();
        builder.Services.AddSingleton<ILiveSearchProvider>(services => new SearxProvider(
            new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            }) { MaxResponseContentBufferSize = 2 * 1024 * 1024 },
            services.GetRequiredService<IOptions<BrowserOptions>>().Value, services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<SearchRouter>();
        builder.Services.AddSingleton(services => new ProviderSettings(
            services.GetRequiredService<IOptions<DatabaseOptions>>().Value,
            services.GetRequiredService<IOptions<BrowserOptions>>().Value));
        builder.Services.AddHostedService<DatabaseInitialization>();
        builder.Services.AddSingleton<IAsyncDocumentStorage>(services =>
            new AsyncDocumentStorage(services.GetRequiredService<IOptions<DatabaseOptions>>().Value));
        builder.Services.AddSingleton<LuceneSearcherSource>(services =>
            new LuceneSearcherSource(services.GetRequiredService<IOptions<IndexingOptions>>().Value));
        builder.Services.AddSingleton(clock ?? TimeProvider.System);
        builder.Services.AddSingleton<BrowserSessions>();
        builder.Services.AddSingleton<ISearchService>(services => new SearchService(
            services.GetRequiredService<LuceneSearcherSource>(),
            services.GetRequiredService<IOptions<SearchOptions>>().Value,
            services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<AsyncCrawlFrontier>(services => new AsyncCrawlFrontier(
            services.GetRequiredService<IOptions<DatabaseOptions>>().Value,
            services.GetRequiredService<IOptions<CrawlingOptions>>().Value,
            services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<ICrawlFrontier>(services => services.GetRequiredService<AsyncCrawlFrontier>());
        builder.Services.AddHostedService<CrawlWorker>();
        builder.Services.AddSingleton<IndexOutbox>(services =>
            new IndexOutbox(services.GetRequiredService<IOptions<DatabaseOptions>>().Value));
        builder.Services.AddSingleton(services => new OperatorJournal(
            services.GetRequiredService<IOptions<DatabaseOptions>>().Value,
            services.GetRequiredService<IOptions<BrowserOptions>>().Value, services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<OperatorMonitor>();
        builder.Services.AddHostedService(services => services.GetRequiredService<OperatorMonitor>());
        builder.Services.AddSingleton<IndexWorker>();
        builder.Services.AddHostedService(services => services.GetRequiredService<IndexWorker>());
        builder.Services.AddSingleton<IAuthorityStorage>(services => new AuthorityStorage(
            services.GetRequiredService<IOptions<DatabaseOptions>>().Value,
            services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<PageRankWorker>();
        builder.Services.AddHostedService(services => services.GetRequiredService<PageRankWorker>());
        builder.Services.AddSingleton<IUrlNormalizer, UrlNormalizer>();
        builder.Services.AddSingleton<IPageExtractor, AngleSharpPageExtractor>();
        builder.Services.AddSingleton<DestinationValidator>(services =>
            new DestinationValidator(services.GetRequiredService<IOptions<CrawlingOptions>>().Value));
        builder.Services.AddSingleton<HostRateLimiter>(services => new HostRateLimiter(
            services.GetRequiredService<IOptions<CrawlingOptions>>().Value,
            services.GetRequiredService<TimeProvider>()));
        builder.Services.AddHttpClient("HearthSearch.Crawler")
            .ConfigurePrimaryHttpMessageHandler(services =>
            {
                var validator = services.GetRequiredService<DestinationValidator>();
                return new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    ConnectCallback = validator.CreateConnectCallback(),
                };
            });
        builder.Services.AddSingleton<RobotsPolicy>(services => new RobotsPolicy(
            services.GetRequiredService<IHttpClientFactory>().CreateClient("HearthSearch.Crawler"),
            services.GetRequiredService<IOptions<CrawlingOptions>>().Value,
            services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<ICrawlFetcher>(services => new CrawlHttpFetcher(
            services.GetRequiredService<IHttpClientFactory>().CreateClient("HearthSearch.Crawler"),
            services.GetRequiredService<IOptions<CrawlingOptions>>().Value,
            services.GetRequiredService<DestinationValidator>(),
            services.GetRequiredService<RobotsPolicy>(),
            services.GetRequiredService<HostRateLimiter>(),
            services.GetRequiredService<TimeProvider>()));
        builder.Services.AddHealthChecks();
        builder.Services.AddResponseCompression(options => options.EnableForHttps = true);

        builder.Services.AddSingleton(services => new ReportStore(
            services.GetRequiredService<IOptions<DatabaseOptions>>().Value, services.GetRequiredService<TimeProvider>()));
        builder.Services.AddHostedService<ReportRetention>();
        builder.Services.AddSingleton(services => new SearchAnalytics(
            services.GetRequiredService<IOptions<DatabaseOptions>>().Value,
            services.GetRequiredService<IOptions<BrowserOptions>>().Value, services.GetRequiredService<TimeProvider>()));
        builder.Services.AddHostedService<AnalyticsWorker>();
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = 429;
            options.AddFixedWindowLimiter("sign-in", limit =>
            {
                limit.Window = TimeSpan.FromMinutes(1);
                limit.PermitLimit = 60;
            });
            options.AddFixedWindowLimiter("reports", limit =>
            {
                limit.Window = TimeSpan.FromMinutes(1);
                limit.PermitLimit = 10;
            });
        });
        var app = builder.Build();
        app.UseRateLimiter();

        // Liveness reports only that the process is running. Dependency checks
        // registered later belong to readiness, so a failing dependency does
        // not cause the process to be restarted.
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
        app.MapHealthChecks("/health/ready");
        app.MapBrowser();

        app.Logger.LogInformation(
            "Hearth Search is starting in the {Environment} environment.",
            app.Environment.EnvironmentName);

        return app;
    }

    private static void AddStructuredLogging(WebApplicationBuilder builder)
    {
        builder.Logging.ClearProviders();
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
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
            .PostConfigure(options =>
            {
                if (!string.IsNullOrWhiteSpace(options.Path)) options.Path = Path.GetFullPath(options.Path);
            })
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
