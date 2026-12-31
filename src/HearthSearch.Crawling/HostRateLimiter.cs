using System.Collections.Concurrent;
using HearthSearch.Core.Configuration;

namespace HearthSearch.Crawling;

public sealed class HostRateLimiter : IDisposable
{
    private readonly SemaphoreSlim globalSlots;
    private readonly int perHostConcurrency;
    private readonly TimeSpan minimumDelay;
    private readonly TimeProvider timeProvider;
    private readonly ConcurrentDictionary<string, HostGate> hosts = new(StringComparer.OrdinalIgnoreCase);

    public HostRateLimiter(CrawlingOptions options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        globalSlots = new SemaphoreSlim(options.GlobalFetchConcurrency, options.GlobalFetchConcurrency);
        perHostConcurrency = options.PerHostConcurrency;
        minimumDelay = options.PerHostMinimumDelay;
        this.timeProvider = timeProvider;
    }

    public async Task<IDisposable> AcquireAsync(
        string host, TimeSpan? crawlDelay, CancellationToken cancellationToken)
    {
        var gate = hosts.GetOrAdd(host, _ => new HostGate(perHostConcurrency));

        await globalSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await gate.Concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var requiredDelay = crawlDelay is not null && crawlDelay.Value > minimumDelay
                    ? crawlDelay.Value
                    : minimumDelay;

                if (requiredDelay > TimeSpan.Zero)
                {
                    await WaitForNextWindowAsync(gate, requiredDelay, cancellationToken).ConfigureAwait(false);
                }

                return new Lease(globalSlots, gate.Concurrency);
            }
            catch
            {
                gate.Concurrency.Release();
                throw;
            }
        }
        catch
        {
            globalSlots.Release();
            throw;
        }
    }

    private async Task WaitForNextWindowAsync(HostGate gate, TimeSpan delay, CancellationToken cancellationToken)
    {
        TimeSpan wait;
        lock (gate.TimingLock)
        {
            var now = timeProvider.GetUtcNow();
            if (gate.NextAllowedAt <= now)
            {
                gate.NextAllowedAt = now + delay;
                return;
            }

            wait = gate.NextAllowedAt - now;
            gate.NextAllowedAt += delay;
        }

        await Task.Delay(wait, timeProvider, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        globalSlots.Dispose();
        foreach (var gate in hosts.Values)
        {
            gate.Concurrency.Dispose();
        }
    }

    private sealed class HostGate(int concurrency)
    {
        public SemaphoreSlim Concurrency { get; } = new(concurrency, concurrency);
        public Lock TimingLock { get; } = new();
        public DateTimeOffset NextAllowedAt { get; set; } = DateTimeOffset.MinValue;
    }

    private sealed class Lease(SemaphoreSlim global, SemaphoreSlim host) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                host.Release();
                global.Release();
            }
        }
    }
}
