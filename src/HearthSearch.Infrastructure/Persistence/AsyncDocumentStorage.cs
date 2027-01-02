using System.Text;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Persistence;

namespace HearthSearch.Infrastructure.Persistence;

public sealed class AsyncDocumentStorage : IAsyncDocumentStorage, IAsyncDisposable
{
    private readonly DocumentStorage storage;
    private readonly DatabaseWorkerQueue readers;
    private readonly DatabaseWorkerQueue writers;
    private readonly int batchSize;
    private readonly int maximumBatchBytes;

    public AsyncDocumentStorage(DatabaseOptions options)
    {
        var errors = options.Validate().ToArray();
        if (errors.Length > 0)
            throw new ArgumentException(string.Join(" ", errors), nameof(options));

        batchSize = options.BatchSize;
        maximumBatchBytes = options.MaximumBatchBytes;
        storage = new DocumentStorage(options.Path);
        readers = new DatabaseWorkerQueue(options.ReadWorkers, options.QueueCapacity);
        writers = new DatabaseWorkerQueue(options.WriteWorkers, options.QueueCapacity);
    }

    public Task<DocumentSummary?> InspectAsync(string url, CancellationToken token) =>
        readers.ExecuteAsync(() => storage.Inspect(url, token), token);

    public Task<bool> RemoveAsync(string url, string id, long version, CancellationToken token) =>
        writers.ExecuteAsync(() => storage.Remove(url, id, version, token), token);

    public Task<StoredDocument?> FindByUrlAsync(string canonicalUrl, CancellationToken cancellationToken)
    {
        if (Encoding.UTF8.GetByteCount(canonicalUrl) > maximumBatchBytes)
            throw new ArgumentException("URL exceeds the database payload limit.", nameof(canonicalUrl));
        return readers.ExecuteAsync(() => storage.FindByUrl(canonicalUrl, cancellationToken), cancellationToken);
    }

    public Task<int> UpsertBatchAsync(IReadOnlyList<StoredDocument> documents, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (documents.Count > batchSize)
            throw new ArgumentException("Batch exceeds the configured record limit.", nameof(documents));
        var snapshot = documents.ToArray();
        if (snapshot.Sum(DocumentBytes) > maximumBatchBytes)
            throw new ArgumentException("Batch exceeds the configured payload limit.", nameof(documents));
        if (snapshot.Length == 0)
            return Task.FromResult(0);
        return writers.ExecuteAsync(() => storage.UpsertBatch(snapshot, cancellationToken), cancellationToken);
    }

    internal static long DocumentBytes(StoredDocument document) =>
        (long)Encoding.UTF8.GetByteCount(document.Id) + Encoding.UTF8.GetByteCount(document.CanonicalUrl) +
        Encoding.UTF8.GetByteCount(document.Host) + Encoding.UTF8.GetByteCount(document.Title) +
        Encoding.UTF8.GetByteCount(document.Body) + Encoding.UTF8.GetByteCount(document.ContentHash) +
        3 * sizeof(long);

    public async ValueTask DisposeAsync()
    {
        await Task.WhenAll(readers.DisposeAsync().AsTask(), writers.DisposeAsync().AsTask()).ConfigureAwait(false);
    }
}
