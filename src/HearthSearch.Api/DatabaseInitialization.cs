using HearthSearch.Core.Configuration;
using HearthSearch.Infrastructure.Persistence;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HearthSearch.Api;

internal sealed class DatabaseInitialization(
    IOptions<DatabaseOptions> options,
    ILogger<DatabaseInitialization> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) =>
        Task.Factory.StartNew(() =>
        {
            string path = Path.GetFullPath(options.Value.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            SchemaMigrator.Migrate(path, cancellationToken);
            logger.LogInformation("Database schema initialized.");
        }, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
