using AngleSharp;
using AngleSharp.Dom;
using HearthSearch.Core.Crawling;

namespace HearthSearch.Crawling;

public sealed class AngleSharpPageExtractor(IUrlNormalizer urlNormalizer) : IPageExtractor
{
    private static readonly HashSet<string> IgnoredTextTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "script",
        "style",
        "noscript",
        "template",
        "svg",
    };

    public async Task<ExtractedPage> ExtractAsync(Uri pageUrl, string html, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pageUrl);
        ArgumentNullException.ThrowIfNull(html);
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedPageUrl = urlNormalizer.Normalize(pageUrl.AbsoluteUri) ?? pageUrl;

        using var context = BrowsingContext.New(Configuration.Default);
        using var document = await context.OpenAsync(
            response => response.Content(html).Address(normalizedPageUrl.AbsoluteUri),
            cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();

        Uri canonicalUrl = ExtractCanonicalUrl(document, normalizedPageUrl);
        string title = ExtractTitle(document);
        string? language = NullIfEmpty(document.DocumentElement?.GetAttribute("lang"));
        string? description = ExtractDescription(document);
        Uri? faviconUrl = ExtractFavicon(document, normalizedPageUrl);

        var headings = ExtractTextItems(document.QuerySelectorAll("h1, h2, h3, h4, h5, h6"));
        var lists = ExtractTextItems(document.QuerySelectorAll("li"));
        var links = ExtractLinks(document, normalizedPageUrl);
        var media = ExtractMedia(document, normalizedPageUrl);
        var anchors = new Dictionary<Uri, string>();
        foreach (var anchor in document.QuerySelectorAll("a[href]"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (HasIgnoredAncestor(anchor) || urlNormalizer.Normalize(anchor.GetAttribute("href") ?? "", normalizedPageUrl) is not Uri destination)
                continue;
            string label = ContentHasher.NormalizeWhitespace(anchor.TextContent);
            if (label.Length > 0)
                anchors.TryAdd(destination, label[..Math.Min(label.Length, 200)]);
        }

        // Remove non-content elements before reading body text.
        foreach (var node in document.QuerySelectorAll("script, style, noscript, template, svg").ToArray())
        {
            node.Remove();
        }

        string text = ContentHasher.NormalizeWhitespace(BodyText(document.Body, cancellationToken));
        string contentHash = ContentHasher.ComputeExactHash(text);
        ulong simHash = ContentHasher.ComputeSimHash(text);

        return new ExtractedPage(
            canonicalUrl,
            title,
            text,
            headings,
            lists,
            language,
            description,
            faviconUrl,
            links,
            media,
            contentHash,
            simHash, anchors);
    }

    // Inner text on adjacent blocks needs a separator even when the source HTML is minified.
    private static string BodyText(INode? body, CancellationToken token)
    {
        if (body is null) return "";
        var text = new System.Text.StringBuilder();
        INode node = body;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (node is IText content) text.Append(content.Data);
            if (IsBlock(node)) text.Append(' ');
            if (node.FirstChild is { } child)
            {
                node = child;
                continue;
            }

            while (node != body && node.NextSibling == null)
            {
                node = node.Parent!;
                if (IsBlock(node)) text.Append(' ');
            }
            if (node == body) return text.ToString();
            node = node.NextSibling!;
        }

        static bool IsBlock(INode node) => node is IElement { LocalName: "h1" or "h2" or "h3" or "h4" or
            "h5" or "h6" or "p" or "li" or "div" or "br" or "td" or "th" or "section" or "article" };
    }

    private Uri ExtractCanonicalUrl(IDocument document, Uri fallback)
    {
        string? href = document.QuerySelector("link[rel='canonical']")?.GetAttribute("href");
        if (string.IsNullOrWhiteSpace(href))
        {
            return fallback;
        }

        return urlNormalizer.Normalize(href, fallback) ?? fallback;
    }

    private static string ExtractTitle(IDocument document)
    {
        string title = ContentHasher.NormalizeWhitespace(document.Title ?? string.Empty);
        if (title.Length > 0)
        {
            return title;
        }

        string? ogTitle = document.QuerySelector("meta[property='og:title']")?.GetAttribute("content");
        return ContentHasher.NormalizeWhitespace(ogTitle ?? string.Empty);
    }

    private static string? ExtractDescription(IDocument document)
    {
        string? description = document.QuerySelector("meta[name='description']")?.GetAttribute("content")
            ?? document.QuerySelector("meta[property='og:description']")?.GetAttribute("content");
        return NullIfEmpty(description);
    }

    private Uri? ExtractFavicon(IDocument document, Uri baseUrl)
    {
        foreach (var link in document.QuerySelectorAll("link[rel]"))
        {
            string? rel = link.GetAttribute("rel");
            if (rel is null || !rel.Contains("icon", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? href = link.GetAttribute("href");
            if (!string.IsNullOrWhiteSpace(href) && urlNormalizer.Normalize(href, baseUrl) is { } resolved)
            {
                return resolved;
            }
        }

        return null;
    }

    private static List<string> ExtractTextItems(IEnumerable<IElement> elements)
    {
        var items = new List<string>();
        foreach (var element in elements)
        {
            if (HasIgnoredAncestor(element))
            {
                continue;
            }

            string text = ContentHasher.NormalizeWhitespace(element.TextContent);
            if (text.Length > 0)
            {
                items.Add(text);
            }
        }

        return items;
    }

    private List<Uri> ExtractLinks(IDocument document, Uri baseUrl)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var links = new List<Uri>();

        foreach (var anchor in document.QuerySelectorAll("a[href]"))
        {
            string? href = anchor.GetAttribute("href");
            if (string.IsNullOrWhiteSpace(href))
            {
                continue;
            }

            var normalized = urlNormalizer.Normalize(href, baseUrl);
            if (normalized is not null && seen.Add(normalized.AbsoluteUri))
            {
                links.Add(normalized);
            }
        }

        return links;
    }

    private List<ExtractedMedia> ExtractMedia(IDocument document, Uri baseUrl)
    {
        var seen = new HashSet<(ExtractedMediaKind, string)>();
        var items = new List<ExtractedMedia>();

        foreach (var img in document.QuerySelectorAll("img[src]"))
        {
            var resolved = urlNormalizer.Normalize(img.GetAttribute("src") ?? string.Empty, baseUrl);
            if (resolved is null || !seen.Add((ExtractedMediaKind.Image, resolved.AbsoluteUri)))
            {
                continue;
            }

            items.Add(new ExtractedMedia(
                ExtractedMediaKind.Image,
                resolved,
                AltText: NullIfEmpty(img.GetAttribute("alt")),
                Title: NullIfEmpty(img.GetAttribute("title")),
                Width: ParsePositiveInt(img.GetAttribute("width")),
                Height: ParsePositiveInt(img.GetAttribute("height"))));
        }

        foreach (var video in document.QuerySelectorAll("video"))
        {
            string? poster = video.GetAttribute("poster");
            string? thumbnailUrl = !string.IsNullOrWhiteSpace(poster)
                ? urlNormalizer.Normalize(poster, baseUrl)?.AbsoluteUri
                : null;
            string? title = NullIfEmpty(video.GetAttribute("title"));
            int? width = ParsePositiveInt(video.GetAttribute("width"));
            int? height = ParsePositiveInt(video.GetAttribute("height"));

            var sources = new List<string>();
            if (video.GetAttribute("src") is { Length: > 0 } directSrc)
            {
                sources.Add(directSrc);
            }

            foreach (var source in video.QuerySelectorAll("source[src]"))
            {
                if (source.GetAttribute("src") is { Length: > 0 } nestedSrc)
                {
                    sources.Add(nestedSrc);
                }
            }

            foreach (string src in sources)
            {
                var resolved = urlNormalizer.Normalize(src, baseUrl);
                if (resolved is null || !seen.Add((ExtractedMediaKind.Video, resolved.AbsoluteUri)))
                {
                    continue;
                }

                items.Add(new ExtractedMedia(
                    ExtractedMediaKind.Video,
                    resolved,
                    Title: title,
                    Width: width,
                    Height: height,
                    ThumbnailUrl: thumbnailUrl));
            }
        }

        return items;
    }

    private static bool HasIgnoredAncestor(IElement element)
    {
        for (var parent = element.ParentElement; parent is not null; parent = parent.ParentElement)
        {
            if (IgnoredTextTags.Contains(parent.TagName))
            {
                return true;
            }
        }

        return false;
    }

    private static string? NullIfEmpty(string? value)
    {
        string normalized = ContentHasher.NormalizeWhitespace(value ?? string.Empty);
        return normalized.Length == 0 ? null : normalized;
    }

    private static int? ParsePositiveInt(string? value) =>
        int.TryParse(value, out int parsed) && parsed > 0 ? parsed : null;
}
