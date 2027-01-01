using System.Text;
using System.Threading.Channels;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Crawling;
using HearthSearch.Infrastructure.Persistence;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HearthSearch.Api;

public sealed class CrawlWorker(AsyncCrawlFrontier frontier, ICrawlFetcher fetcher, IPageExtractor extractor,
    IOptions<CrawlingOptions> configuration, ILogger<CrawlWorker> logger) : BackgroundService
{
    private sealed record Work(CrawlLease Lease, FetchResult Result, TaskCompletionSource Done);
    private readonly CrawlingOptions options = configuration.Value;
    private readonly Channel<Work> pages = Channel.CreateBounded<Work>(configuration.Value.BoundedStageCapacity);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var parsers = Enumerable.Range(0, options.ParseWorkers).Select(_ => ParseAsync()).ToArray();
        var active = new List<Task>();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                foreach (var completed in active.Where(task => task.IsCompleted).ToArray())
                {
                    active.Remove(completed);
                    await completed;
                }
                if (active.Count == options.GlobalFetchConcurrency)
                {
                    await await Task.WhenAny(active);
                    continue;
                }
                var leases = await frontier.LeaseAsync(options.GlobalFetchConcurrency - active.Count, stoppingToken);
                foreach (var lease in leases)
                    active.Add(KeepLeaseAsync(lease, stoppingToken));
                if (leases.Count == 0)
                    await Task.Delay(250, stoppingToken);
            }
        }
        finally
        {
            try { await Task.WhenAll(active); }
            finally
            {
                pages.Writer.Complete();
                await Task.WhenAll(parsers);
            }
        }
    }

    private async Task KeepLeaseAsync(CrawlLease lease, CancellationToken token)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        var processing = ProcessAsync(lease, attempt.Token);
        try
        {
            while (!processing.IsCompleted)
            {
                var delay = Task.Delay(options.LeaseDuration / 2, attempt.Token);
                if (await Task.WhenAny(processing, delay) == processing || token.IsCancellationRequested)
                    break;
                if (await frontier.RenewAsync(lease, token) is null)
                    break;
            }
        }
        finally
        {
            await attempt.CancelAsync();
            await processing;
        }
    }

    private async Task ProcessAsync(CrawlLease lease, CancellationToken token)
    {
        try
        {
            var request = await frontier.PrepareAsync(lease, token);
            var result = await fetcher.FetchAsync(request, token);
            if (result.Outcome is FetchOutcome.Ok or FetchOutcome.NotModified)
            {
                var work = new Work(lease, result, new(TaskCreationOptions.RunContinuationsAsynchronously));
                await pages.Writer.WriteAsync(work, token);
                await work.Done.Task;
            }
            else
            {
                bool retry = result.Outcome is FetchOutcome.TransientError or FetchOutcome.RateLimited;
                await frontier.FailAsync(lease, retry, result.RetryAfter, result.Outcome, CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            await frontier.ReleaseAsync(lease, TimeSpan.Zero, CancellationToken.None);
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Failed crawl attempt for job {JobId}", lease.JobId);
            await frontier.FailAsync(lease, true, null, CancellationToken.None);
        }
    }

    private async Task ParseAsync()
    {
        await foreach (var work in pages.Reader.ReadAllAsync())
        {
            try
            {
                var result = work.Result;
                var page = result.Outcome == FetchOutcome.NotModified ? null :
                    await extractor.ExtractAsync(result.FinalUrl, Encoding.UTF8.GetString(result.Content!), CancellationToken.None);
                await frontier.SaveAsync(work.Lease, result, page, CancellationToken.None);
                work.Done.SetResult();
            }
            catch (Exception error)
            {
                work.Done.SetException(error);
            }
        }
    }
}
