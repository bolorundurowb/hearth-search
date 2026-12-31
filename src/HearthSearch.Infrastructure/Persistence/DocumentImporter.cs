using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Persistence;

namespace HearthSearch.Infrastructure.Persistence;

public sealed record ImportDocument(string CanonicalUrl, string Title, string Body, long Version,
    long FetchedAt, long UpdatedAt);

public sealed record ImportResult(long Read, long Written);

public sealed class DocumentImporter(IAsyncDocumentStorage storage, DatabaseOptions options)
{
    public async Task<ImportResult> ImportAsync(IEnumerable<ImportDocument> documents, CancellationToken cancellationToken)
    {
        var errors = options.Validate().ToArray();
        if (errors.Length > 0)
            throw new ArgumentException(string.Join(" ", errors), nameof(options));

        var batch = new List<StoredDocument>();
        long bytes = 0, read = 0, written = 0;
        var elapsed = Stopwatch.StartNew();
        foreach (var input in documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Uri.TryCreate(input.CanonicalUrl, UriKind.Absolute, out var url) ||
                (url.Scheme != "http" && url.Scheme != "https") || url.UserInfo.Length != 0 ||
                url.Fragment.Length != 0 || input.Version < 1)
                throw new ArgumentException("Import requires a canonical HTTP(S) URL and a positive version.", nameof(documents));

            var document = new StoredDocument(Hash(input.CanonicalUrl), input.CanonicalUrl, url.IdnHost,
                input.Title, input.Body, Hash(input.Body), input.Version, input.FetchedAt, input.UpdatedAt);
            long size = AsyncDocumentStorage.DocumentBytes(document);
            if (size > options.MaximumBatchBytes)
                throw new ArgumentException("Document exceeds the configured payload limit.", nameof(documents));

            if (batch.Count > 0 && (batch.Count == options.BatchSize ||
                bytes + size > options.MaximumBatchBytes || elapsed.Elapsed >= options.FlushInterval))
            {
                written += await storage.UpsertBatchAsync(batch, cancellationToken).ConfigureAwait(false);
                batch.Clear();
                bytes = 0;
                elapsed.Restart();
            }

            batch.Add(document);
            bytes += size;
            read++;
        }

        if (batch.Count > 0)
            written += await storage.UpsertBatchAsync(batch, cancellationToken).ConfigureAwait(false);
        return new ImportResult(read, written);
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
