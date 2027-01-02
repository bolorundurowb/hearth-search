namespace HearthSearch.Core.Indexing;

// Field names shared by the index writer and the query pipeline. Renaming a field requires a new schema version.
public static class IndexFields
{
    public const string ContentHash = "content_hash";
    public const string SimHash = "sim_hash";
    public const string IncomingAnchor = "incoming_anchor";
    public const string Id = "id";
    public const string DocumentVersion = "version";
    public const string Url = "url";
    public const string Host = "host";
    public const string FileExtension = "filetype";
    public const string Title = "title";
    public const string Headings = "headings";
    public const string Body = "body";
    public const string Language = "language";
    public const string MediaKind = "media_kind";
    public const string MediaUrl = "media_url";
    public const string MediaText = "media_text";
    public const string MediaMetadata = "media_metadata";
    public const string Authority = "authority";
    public const string UpdatedAt = "updated_at";
    public const string Favicon = "favicon";

    public const string ImageKind = "image";
    public const string VideoKind = "video";
}
