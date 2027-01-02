using HearthSearch.Core.Configuration;
using HearthSearch.Infrastructure.Persistence;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HearthSearch.Api;

internal sealed class DatabaseInitialization(
    IOptions<DatabaseOptions> options,
    ProviderSettings providers,
    ILogger<DatabaseInitialization> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await Task.Factory.StartNew(() =>
        {
            string path = Path.GetFullPath(options.Value.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            SchemaMigrator.Migrate(path, cancellationToken);
            logger.LogInformation("Database schema initialized.");
        }, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await providers.LoadAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
