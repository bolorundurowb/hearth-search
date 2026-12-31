using System.Text.Json;
using HearthSearch.Core.Indexing;
using Lucene.Net.Analysis;
using Lucene.Net.Analysis.Core;
using Lucene.Net.Analysis.Standard;
using Lucene.Net.Analysis.Util;
using Lucene.Net.Documents;
using Lucene.Net.Util;

namespace HearthSearch.Indexing.Lucene;

public static class IndexSchema
{
    public const string Version = "1";
    public const string AnalyzerVersion = "1";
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

    // Query-time weights for subsequent BM25 retrieval.
    public const float TitleBoost = 3f;
    public const float HeadingsBoost = 2f;
    public const float BodyBoost = 1f;

    public static Analyzer CreateAnalyzer() => new FieldAnalyzer();

    public static Document CreateDocument(IndexedDocument source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source.Id);
        if (source.Version < 1)
            throw new ArgumentOutOfRangeException(nameof(source), "Document version must be positive.");
        if (!double.IsFinite(source.Authority) || source.Authority < 0)
            throw new ArgumentOutOfRangeException(nameof(source), "Authority must be finite and nonnegative.");
        if (!Uri.TryCreate(source.CanonicalUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
            throw new ArgumentException("A canonical HTTP(S) URL is required.", nameof(source));

        string extension = Path.GetExtension(uri.AbsolutePath).TrimStart('.').ToLowerInvariant();
        var document = new Document
        {
            new StringField(Id, source.Id, Field.Store.YES),
            new SortedDocValuesField(Id, new BytesRef(source.Id)),
            new Int64Field(DocumentVersion, source.Version, Field.Store.YES),
            new NumericDocValuesField(DocumentVersion, source.Version),
            new StringField(Url, source.CanonicalUrl, Field.Store.YES),
            new StringField(Host, uri.IdnHost.ToLowerInvariant(), Field.Store.YES),
            new StringField(FileExtension, extension, Field.Store.YES),
            new TextField(Title, source.Title, Field.Store.YES),
            new TextField(Body, source.Body, Field.Store.YES),
            new StringField(Language, source.Language.ToLowerInvariant(), Field.Store.YES),
            new DoubleField(Authority, source.Authority, Field.Store.YES),
            new DoubleDocValuesField(Authority, source.Authority),
            new Int64Field(UpdatedAt, source.UpdatedAt, Field.Store.YES),
            new NumericDocValuesField(UpdatedAt, source.UpdatedAt)
        };

        foreach (string heading in source.Headings)
            document.Add(new TextField(Headings, heading, Field.Store.YES));

        foreach (var media in source.Media)
        {
            document.Add(new StringField(MediaKind, media.Kind.ToLowerInvariant(), Field.Store.NO));
            document.Add(new StringField(MediaUrl, media.Url, Field.Store.NO));
            document.Add(new TextField(MediaText, $"{media.Title} {media.AltText}", Field.Store.NO));
            document.Add(new StoredField(MediaMetadata, JsonSerializer.Serialize(media)));
        }

        return document;
    }

    public static IndexedDocument ReadDocument(Document document) => new(
        document.Get(Id),
        document.GetField(DocumentVersion).GetInt64Value()!.Value,
        document.Get(Url),
        document.Get(Title),
        document.Get(Body),
        document.GetValues(Headings),
        document.Get(Language),
        document.GetField(UpdatedAt).GetInt64Value()!.Value,
        document.GetField(Authority).GetDoubleValue()!.Value,
        document.GetValues(MediaMetadata).Select(value => JsonSerializer.Deserialize<IndexedMedia>(value)!).ToArray());

    private sealed class FieldAnalyzer() : AnalyzerWrapper(PER_FIELD_REUSE_STRATEGY)
    {
        private readonly Analyzer text = new StandardAnalyzer(LuceneVersion.LUCENE_48, CharArraySet.Empty);
        private readonly Analyzer exact = new KeywordAnalyzer();

        protected override Analyzer GetWrappedAnalyzer(string fieldName) => fieldName switch
        {
            Id or Url or Host or FileExtension or Language or MediaKind or MediaUrl => exact,
            _ => text
        };

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                text.Dispose();
                exact.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}