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
    public const string Id = IndexFields.Id;
    public const string DocumentVersion = IndexFields.DocumentVersion;
    public const string Url = IndexFields.Url;
    public const string Host = IndexFields.Host;
    public const string FileExtension = IndexFields.FileExtension;
    public const string Title = IndexFields.Title;
    public const string Headings = IndexFields.Headings;
    public const string Body = IndexFields.Body;
    public const string Language = IndexFields.Language;
    public const string MediaKind = IndexFields.MediaKind;
    public const string MediaUrl = IndexFields.MediaUrl;
    public const string MediaText = IndexFields.MediaText;
    public const string MediaMetadata = IndexFields.MediaMetadata;
    public const string Authority = IndexFields.Authority;
    public const string UpdatedAt = IndexFields.UpdatedAt;
    public const string Favicon = IndexFields.Favicon;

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
            new SortedDocValuesField(Host, new BytesRef(uri.IdnHost.ToLowerInvariant())),
            new StringField(FileExtension, extension, Field.Store.YES),
            new TextField(Title, source.Title, Field.Store.YES),
            new TextField(Body, source.Body, Field.Store.YES),
            new StringField(Language, source.Language.ToLowerInvariant(), Field.Store.YES),
            new DoubleField(Authority, source.Authority, Field.Store.YES),
            new DoubleDocValuesField(Authority, source.Authority),
            new Int64Field(UpdatedAt, source.UpdatedAt, Field.Store.YES),
            new NumericDocValuesField(UpdatedAt, source.UpdatedAt)
        };

        if (!string.IsNullOrEmpty(source.ContentHash) && source.Body.Length > 0)
            {
            document.Add(new StoredField(IndexFields.ContentHash, source.ContentHash));
            document.Add(new SortedDocValuesField(IndexFields.ContentHash, new BytesRef(source.ContentHash)));
        }
        if (source.SimHash is ulong fingerprint && source.Body.Length >= 200)
            {
            document.Add(new StoredField(IndexFields.SimHash, unchecked((long)fingerprint)));
            document.Add(new NumericDocValuesField(IndexFields.SimHash, unchecked((long)fingerprint)));
        }
        foreach (string anchor in source.IncomingAnchors ?? [])
            document.Add(new TextField(IndexFields.IncomingAnchor, anchor, Field.Store.YES));
        if (source.FaviconUrl is not null)
            document.Add(new StoredField(Favicon, source.FaviconUrl));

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
        document.GetValues(MediaMetadata).Select(value => JsonSerializer.Deserialize<IndexedMedia>(value)!).ToArray(),
        document.Get(Favicon), document.Get(IndexFields.ContentHash),
        document.GetField(IndexFields.SimHash)?.GetInt64Value() is long fingerprint ? unchecked((ulong)fingerprint) : null,
        document.GetValues(IndexFields.IncomingAnchor));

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