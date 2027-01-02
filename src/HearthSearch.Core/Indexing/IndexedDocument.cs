namespace HearthSearch.Core.Indexing;

public sealed record IndexedMedia(
    string Kind,
    string Url,
    string? Title = null,
    string? AltText = null,
    int? Width = null,
    int? Height = null,
    string? ThumbnailUrl = null,
    int? DurationSeconds = null);

// The index is a derived view. Persistence owns identity and version assignment.
public sealed record IndexedDocument(
    string Id,
    long Version,
    string CanonicalUrl,
    string Title,
    string Body,
    IReadOnlyList<string> Headings,
    string Language,
    long UpdatedAt,
    double Authority,
    IReadOnlyList<IndexedMedia> Media,
    string? FaviconUrl = null, string? ContentHash = null, ulong? SimHash = null, IReadOnlyList<string>? IncomingAnchors = null);
