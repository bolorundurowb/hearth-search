using HearthSearch.Core.Crawling;
using HearthSearch.Crawling;
using Xunit;

namespace HearthSearch.UnitTests;

public sealed class PageExtractionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AdjacentBlocksPreserveSearchTermsAndInlineWords()
    {
        var page = await new AngleSharpPageExtractor(new UrlNormalizer()).ExtractAsync(
            new Uri("https://example.org"), "<h1>Bread</h1><p>Home<em>made</em> loaves</p>", Token);
        Assert.Equal("Bread Homemade loaves", page.Text);
    }

    [Theory]
    [InlineData("HTTPS://Example.ORG:443/docs/index.html?b=2&utm_source=news&a=1#section", "https://example.org/docs/index.html?a=1&b=2")]
    [InlineData("http://example.org:80", "http://example.org/")]
    [InlineData("https://example.org/path/?fbclid=abc&gclid=xyz", "https://example.org/path/")]
    public void UrlNormalizerCanonicalizesUrlsAndStripsTrackingParameters(string input, string expected)
    {
        var normalizer = new UrlNormalizer();

        var result = normalizer.Normalize(input);

        Assert.NotNull(result);
        Assert.Equal(expected, result.AbsoluteUri);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("mailto:test@example.org")]
    [InlineData("https://user:secret@example.org/")]
    [InlineData("")]
    public void UrlNormalizerRejectsUnsupportedUrls(string input)
    {
        var normalizer = new UrlNormalizer();

        Assert.Null(normalizer.Normalize(input, new Uri("https://example.org/")));
    }

    [Fact]
    public void ContentHasherDetectsExactAndNearDuplicates()
    {
        const string original = "Hearth Search is a self-hosted web search engine built on .NET 10 with Turso and Lucene.";
        const string whitespaceVariant = "Hearth  Search\nis a self-hosted\tweb search engine built on .NET 10 with Turso and Lucene.";
        const string nearDuplicate = "Hearth Search is a self-hosted web search engine built on .NET 10 with Turso and Lucene today.";
        const string unrelated = "Baking sourdough bread requires flour, water, salt, fermentation time and a hot Dutch oven.";

        Assert.Equal(ContentHasher.ComputeExactHash(original), ContentHasher.ComputeExactHash(whitespaceVariant));
        Assert.NotEqual(ContentHasher.ComputeExactHash(original), ContentHasher.ComputeExactHash(nearDuplicate));

        ulong originalSim = ContentHasher.ComputeSimHash(original);
        ulong nearSim = ContentHasher.ComputeSimHash(nearDuplicate);
        ulong unrelatedSim = ContentHasher.ComputeSimHash(unrelated);

        Assert.True(ContentHasher.HammingDistance(originalSim, nearSim) < ContentHasher.HammingDistance(originalSim, unrelatedSim));
        Assert.True(ContentHasher.IsNearDuplicate(originalSim, nearSim, maximumDistance: 8));
        Assert.False(ContentHasher.IsNearDuplicate(originalSim, unrelatedSim, maximumDistance: 8));
    }

    [Fact]
    public async Task ExtractorParsesContentLinksMediaAndMetadata()
    {
        const string html = """
            <!doctype html>
            <html lang="en">
            <head>
                <title>  Hearth   Guide  </title>
                <meta name="description" content="Self-hosted search setup guide.">
                <link rel="canonical" href="/guide?utm_medium=email">
                <link rel="icon" href="/assets/icon.png">
                <style>.hidden { display: none; }</style>
                <script>console.log('ignore me');</script>
            </head>
            <body>
                <h1>Getting Started</h1>
                <p>Welcome to Hearth Search.</p>
                <h2>Steps</h2>
                <ol>
                    <li>Install .NET 10</li>
                    <li>Run the crawler</li>
                </ol>
                <a href="/docs/intro#top">Intro</a>
                <a href="/docs/intro?utm_source=nav">Intro duplicate</a>
                <a href="mailto:help@example.org">Email</a>
                <img src="/images/logo.png" alt="Hearth logo" title="Logo" width="320" height="120">
                <video poster="/images/poster.jpg" title="Demo" width="640" height="360">
                    <source src="/videos/demo.mp4">
                </video>
            </body>
            </html>
            """;

        var extractor = new AngleSharpPageExtractor(new UrlNormalizer());
        var page = await extractor.ExtractAsync(new Uri("https://example.org/guide?ref=home"), html, Token);

        Assert.Equal("https://example.org/guide", page.CanonicalUrl.AbsoluteUri);
        Assert.Equal("Hearth Guide", page.Title);
        Assert.Equal("en", page.Language);
        Assert.Equal("Self-hosted search setup guide.", page.Description);
        Assert.Equal("https://example.org/assets/icon.png", page.FaviconUrl?.AbsoluteUri);
        Assert.Equal(["Getting Started", "Steps"], page.Headings);
        Assert.Equal(["Install .NET 10", "Run the crawler"], page.Lists);
        Assert.Contains("Welcome to Hearth Search.", page.Text);
        Assert.DoesNotContain("ignore me", page.Text);
        Assert.DoesNotContain("display: none", page.Text);
        Assert.Equal(["https://example.org/docs/intro"], page.Links.Select(link => link.AbsoluteUri));
        Assert.Equal(2, page.Media.Count);

        var image = Assert.Single(page.Media, item => item.Kind == ExtractedMediaKind.Image);
        Assert.Equal("https://example.org/images/logo.png", image.Url.AbsoluteUri);
        Assert.Equal("Hearth logo", image.AltText);
        Assert.Equal(320, image.Width);
        Assert.Equal(120, image.Height);

        var video = Assert.Single(page.Media, item => item.Kind == ExtractedMediaKind.Video);
        Assert.Equal("https://example.org/videos/demo.mp4", video.Url.AbsoluteUri);
        Assert.Equal("https://example.org/images/poster.jpg", video.ThumbnailUrl);
        Assert.Equal("Demo", video.Title);
        Assert.NotEmpty(page.ContentHash);
        Assert.NotEqual(0UL, page.SimHash);
    }
}
