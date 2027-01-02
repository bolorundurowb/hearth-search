using System.Text.Json;
using HearthSearch.Core.Crawling;
using HearthSearch.Core.Persistence;

namespace HearthSearch.Infrastructure.Persistence;

internal sealed record PageMetadata(string[] Headings, string? Language, string? ETag,
    DateTimeOffset? LastModified, string? Description, Uri? Favicon, ulong SimHash, string MediaHash);

internal sealed partial class CrawlFrontierStorage
{
    public FetchRequest Prepare(CrawlLease lease, CancellationToken token) =>
        ReadSnapshot(connection =>
        {
            var job = ReadJob(connection, lease.JobId, countEntries: false)!;
            PageMetadata? metadata = null;
            Read(connection, "SELECT metadata FROM documents WHERE canonical_url = $url AND metadata IS NOT NULL",
                row => metadata = JsonSerializer.Deserialize<PageMetadata>(row.GetString(0)),
                ("$url", lease.Url.AbsoluteUri));
            return new FetchRequest(lease.Url, metadata?.ETag, metadata?.LastModified, job.Definition.Scope);
        }, token);

    public bool Save(CrawlLease lease, FetchResult result, ExtractedPage? page, CancellationToken token) =>
        Write(connection =>
        {
            long now = Now;
            LockJob(connection, lease.JobId);
            var definition = ReadJob(connection, lease.JobId, countEntries: false)!.Definition;
            var interval = definition.Scope.IntervalHours is int hours ? TimeSpan.FromHours(hours) : options.RefreshInterval;
            if (!UpdateLease(connection, lease, """
                status = 'pending', lease_token = NULL, lease_expires_at = NULL, attempt_count = 0, due_at = $due
                """, ("$due", now + (long)interval.TotalMilliseconds)))
                return false;

            DatabaseConnection.Execute(connection, """
                UPDATE crawl_activity SET visits = visits + 1, last_visit = $now WHERE job_id = $job
                """, ("$now", now), ("$job", lease.JobId));
            if (page is null)
            {
                if (result.Outcome != FetchOutcome.NotModified || Change(connection,
                    "UPDATE documents SET fetched_at = $now WHERE canonical_url = $url",
                    ("$now", now), ("$url", lease.Url.AbsoluteUri)) != 1)
                    throw new InvalidOperationException("Missing document for conditional response.");
                Change(connection, """
                    UPDATE crawl_activity SET first_document = (SELECT id FROM documents WHERE canonical_url = $url)
                    WHERE job_id = $job AND first_document IS NULL
                    """, ("$url", lease.Url.AbsoluteUri), ("$job", lease.JobId));
                return true;
            }

            var url = page.CanonicalUrl == result.FinalUrl && definition.Scope.Allows(page.CanonicalUrl)
                ? page.CanonicalUrl : lease.Url;
            string id = Guid.NewGuid().ToString("N");
            long version = 0;
            string? hash = null;
            string? metadata = null;
            string? title = null;
            Read(connection, "SELECT id, version, content_hash, metadata, title FROM documents WHERE canonical_url = $url",
                row =>
                {
                    id = row.GetString(0);
                    version = row.GetInt64(1);
                    hash = row.GetString(2);
                    metadata = row.IsDBNull(3) ? null : row.GetString(3);
                    title = row.GetString(4);
                }, ("$url", url.AbsoluteUri));

            var details = JsonSerializer.Serialize(new PageMetadata(page.Headings.ToArray(), page.Language,
                result.ETag, result.LastModified, page.Description, page.FaviconUrl, page.SimHash,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(page.Media)))));
            if (hash != page.ContentHash || title != page.Title || metadata != details)
                DocumentStorage.WriteDocument(connection, new StoredDocument(id, url.AbsoluteUri, url.IdnHost,
                    page.Title, page.Text, page.ContentHash, version + 1, now, now), token);
            Change(connection, "UPDATE documents SET metadata = $data, fetched_at = $now WHERE id = $id",
                ("$data", details), ("$now", now), ("$id", id));
            Change(connection, "UPDATE crawl_activity SET first_document = $id WHERE job_id = $job AND first_document IS NULL",
                ("$id", id), ("$job", lease.JobId));
            var previousAnchors = new Dictionary<string, string>(StringComparer.Ordinal);
            Read(connection, "SELECT destination_url, anchor_text FROM links WHERE source_document_id = $id AND anchor_text IS NOT NULL AND anchor_text <> ''",
                row => previousAnchors.Add(row.GetString(0), row.GetString(1)), ("$id", id));
            Change(connection, "DELETE FROM links WHERE source_document_id = $id", ("$id", id));
            Change(connection, "DELETE FROM media WHERE document_id = $id", ("$id", id));
            var affected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var link in page.Links.Where(IsSupported).Distinct())
            {
                token.ThrowIfCancellationRequested();
                Change(connection, "INSERT INTO links(source_document_id, destination_url, anchor_text) VALUES ($id, $url, $anchor)",
                    ("$id", id), ("$url", link.AbsoluteUri), ("$anchor", page.Anchors?.GetValueOrDefault(link) ?? ""));
                string label = page.Anchors?.GetValueOrDefault(link) ?? "";
                if (previousAnchors.Remove(link.AbsoluteUri, out string? previous) ? previous != label : label.Length > 0)
                    affected.Add(link.AbsoluteUri);
            }
            affected.UnionWith(previousAnchors.Keys);
            foreach (string destination in affected)
            {
                token.ThrowIfCancellationRequested();
                Change(connection, "UPDATE documents SET version = version + 1 WHERE canonical_url = $url AND id <> $id",
                    ("$url", destination), ("$id", id));
                Change(connection, """
                    INSERT INTO index_changes(document_id, document_version, operation)
                    SELECT id, version, 'upsert' FROM documents WHERE canonical_url = $url AND id <> $id
                    """, ("$url", destination), ("$id", id));
            }
            foreach (var item in page.Media.DistinctBy(item => (item.Kind, item.Url)))
            {
                token.ThrowIfCancellationRequested();
                Change(connection, """
                    INSERT INTO media(document_id, kind, url, alt_text, title, width, height, metadata)
                    VALUES ($id, $kind, $url, $alt, $title, $width, $height, $thumbnail)
                    """, ("$id", id), ("$kind", item.Kind.ToString().ToLowerInvariant()), ("$url", item.Url.AbsoluteUri),
                    ("$alt", item.AltText ?? ""), ("$title", item.Title ?? ""), ("$width", item.Width ?? 0),
                    ("$height", item.Height ?? 0), ("$thumbnail", item.ThumbnailUrl ?? ""));
            }
            AddEntries(connection, lease.JobId, definition,
                page.Links.Select(link => new FrontierEntry(link, lease.Depth + 1)), token);
            return true;
        }, token);
}
