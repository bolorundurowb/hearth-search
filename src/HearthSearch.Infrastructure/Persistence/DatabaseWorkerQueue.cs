using System.Diagnostics.Metrics;
using System.Threading.Channels;
using HearthSearch.Core.Diagnostics;

namespace HearthSearch.Infrastructure.Persistence;

internal sealed class DatabaseWorkerQueue : IAsyncDisposable
{
    private static readonly UpDownCounter<int> QueuedItems = HearthSearchTelemetry.Meter.CreateUpDownCounter<int>(
        "database.queue.items", "{operation}", "Database operations accepted by a queue and not yet started.");

    private readonly Channel<Action> queue;
    private readonly Task[] workers;

    public DatabaseWorkerQueue(int concurrency, int capacity)
    {
        queue = Channel.CreateBounded<Action>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = concurrency == 1,
            AllowSynchronousContinuations = false
        });
        workers = Enumerable.Range(0, concurrency)
            .Select(_ => Task.Factory.StartNew(Run, CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
    }

    public async Task<T> ExecuteAsync<T>(Func<T> operation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        // A queued item can be cancelled without running native work. Once it
        // starts, completion belongs to the worker, including the commit result.
        int started = 0;
        using var registration = cancellationToken.Register(() =>
        {
            if (Interlocked.CompareExchange(ref started, 1, 0) == 0)
                completion.TrySetCanceled(cancellationToken);
        });
        await queue.Writer.WriteAsync(() =>
        {
            if (Interlocked.CompareExchange(ref started, 1, 0) != 0)
                return;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                completion.TrySetResult(operation());
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                completion.TrySetCanceled(cancellationToken);
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        }, cancellationToken).ConfigureAwait(false);
        QueuedItems.Add(1);

        return await completion.Task.ConfigureAwait(false);
    }

    private void Run()
    {
        while (queue.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            if (queue.Reader.TryRead(out var work))
            {
                QueuedItems.Add(-1);
                work();
            }
    }

    public async ValueTask DisposeAsync()
    {
        queue.Writer.TryComplete();
        await Task.WhenAll(workers).ConfigureAwait(false);
    }
}
