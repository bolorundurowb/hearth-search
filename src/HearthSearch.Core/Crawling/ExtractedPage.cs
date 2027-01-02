namespace HearthSearch.Core.Crawling;

public enum ExtractedMediaKind
{
    Image,
    Video,
}

public sealed record ExtractedMedia(
    ExtractedMediaKind Kind,
    Uri Url,
    string? AltText = null,
    string? Title = null,
    int? Width = null,
    int? Height = null,
    string? ThumbnailUrl = null);

public sealed record ExtractedPage(
    Uri CanonicalUrl,
    string Title,
    string Text,
    IReadOnlyList<string> Headings,
    IReadOnlyList<string> Lists,
    string? Language,
    string? Description,
    Uri? FaviconUrl,
    IReadOnlyList<Uri> Links,
    IReadOnlyList<ExtractedMedia> Media,
    string ContentHash,
    ulong SimHash, IReadOnlyDictionary<Uri, string>? Anchors = null);

public interface IUrlNormalizer
{
    Uri? Normalize(string rawUrl, Uri? baseUrl = null);
}

public interface IPageExtractor
{
    Task<ExtractedPage> ExtractAsync(Uri pageUrl, string html, CancellationToken cancellationToken);
}
