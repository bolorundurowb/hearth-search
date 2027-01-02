using HearthSearch.Core.Configuration;
using HearthSearch.Core.Indexing;
using HearthSearch.Indexing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HearthSearch.Api;

public sealed class PageRankWorker(
    IAuthorityStorage storage,
    IOptions<IndexingOptions> configuration,
    TimeProvider clock,
    ILogger<PageRankWorker> logger) : BackgroundService
{
    public async Task<AuthorityPublication?> RunOnceAsync(CancellationToken cancellationToken)
    {
        var options = configuration.Value;
        var graph = await storage.ReadLinkGraphAsync(cancellationToken).ConfigureAwait(false);
        if (graph.DocumentIds.Count == 0)
            return null;

        var scores = PageRankCalculator.Compute(
            graph,
            options.PageRankDampingFactor,
            options.PageRankMaxIterations,
            options.PageRankConvergenceTolerance,
            cancellationToken, options.PageRankInternalLinkWeight, options.PageRankDistinctReferringHosts);

        var publication = await storage.PublishGenerationAsync(
            scores,
            options.PageRankMinimumScoreDelta,
            cancellationToken).ConfigureAwait(false);

        logger.LogInformation(
            "Published PageRank generation {Generation} for {DocumentCount} documents ({ReindexedCount} queued for reindexing).",
            publication.Generation, publication.PublishedCount, publication.ReindexedCount);

        return publication;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = configuration.Value.PageRankInterval;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, clock, stoppingToken).ConfigureAwait(false);
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                logger.LogError(error, "PageRank authority computation failed.");
            }
        }
    }
}
