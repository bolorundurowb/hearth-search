using HearthSearch.Core.Crawling;
using HearthSearch.Crawling;
using Xunit;
using OmniAssert;

namespace HearthSearch.UnitTests;

public sealed class PageExtractionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AdjacentBlocksPreserveSearchTermsAndInlineWords()
    {
        var page = await new AngleSharpPageExtractor(new UrlNormalizer()).ExtractAsync(
            new Uri("https://example.org"), "<h1>Bread</h1><p>Home<em>made</em> loaves</p>", Token);
        Ensure.Must(page.Text).Be("Bread Homemade loaves");
    }

    [Theory]
    [InlineData("HTTPS://Example.ORG:443/docs/index.html?b=2&utm_source=news&a=1#section", "https://example.org/docs/index.html?a=1&b=2")]
    [InlineData("http://example.org:80", "http://example.org/")]
    [InlineData("https://example.org/path/?fbclid=abc&gclid=xyz", "https://example.org/path/")]
    public void UrlNormalizerCanonicalizesUrlsAndStripsTrackingParameters(string input, string expected)
    {
        var normalizer = new UrlNormalizer();

        var result = normalizer.Normalize(input);

        Ensure.Must((object?)(result)).NotBeNull();
        Ensure.Must(result.AbsoluteUri).Be(expected);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("mailto:test@example.org")]
    [InlineData("https://user:secret@example.org/")]
    [InlineData("")]
    public void UrlNormalizerRejectsUnsupportedUrls(string input)
    {
        var normalizer = new UrlNormalizer();

        Ensure.Must((object?)(normalizer.Normalize(input, new Uri("https://example.org/")))).BeNull();
    }

    [Fact]
    public void ContentHasherDetectsExactAndNearDuplicates()
    {
        const string original = "Hearth Search is a self-hosted web search engine built on .NET 10 with Turso and Lucene.";
        const string whitespaceVariant = "Hearth  Search\nis a self-hosted\tweb search engine built on .NET 10 with Turso and Lucene.";
        const string nearDuplicate = "Hearth Search is a self-hosted web search engine built on .NET 10 with Turso and Lucene today.";
        const string unrelated = "Baking sourdough bread requires flour, water, salt, fermentation time and a hot Dutch oven.";

        Ensure.Must(ContentHasher.ComputeExactHash(whitespaceVariant)).Be(ContentHasher.ComputeExactHash(original));
        Ensure.Must(!Equals(ContentHasher.ComputeExactHash(original), ContentHasher.ComputeExactHash(nearDuplicate))).BeTrue();

        ulong originalSim = ContentHasher.ComputeSimHash(original);
        ulong nearSim = ContentHasher.ComputeSimHash(nearDuplicate);
        ulong unrelatedSim = ContentHasher.ComputeSimHash(unrelated);

        Ensure.Must(ContentHasher.HammingDistance(originalSim, nearSim) < ContentHasher.HammingDistance(originalSim, unrelatedSim)).BeTrue();
        Ensure.Must(ContentHasher.IsNearDuplicate(originalSim, nearSim, maximumDistance: 8)).BeTrue();
        Ensure.Must(ContentHasher.IsNearDuplicate(originalSim, unrelatedSim, maximumDistance: 8)).BeFalse();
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

        Ensure.Must(page.CanonicalUrl.AbsoluteUri).Be("https://example.org/guide");
        Ensure.Must(page.Title).Be("Hearth Guide");
        Ensure.Must(page.Language).Be("en");
        Ensure.Must(page.Description).Be("Self-hosted search setup guide.");
        Ensure.Must(page.FaviconUrl?.AbsoluteUri).Be("https://example.org/assets/icon.png");
        Ensure.Must(page.Headings).BeSequenceEqual(["Getting Started", "Steps"]);
        Ensure.Must(page.Lists).BeSequenceEqual(["Install .NET 10", "Run the crawler"]);
        Ensure.Must(page.Text).Contain("Welcome to Hearth Search.");
        Ensure.Must(page.Text).NotContain("ignore me");
        Ensure.Must(page.Text).NotContain("display: none");
        Ensure.Must(page.Links.Select(link => link.AbsoluteUri)).BeSequenceEqual(["https://example.org/docs/intro"]);
        Ensure.Must(page.Media.Count).Be(2);

        var image = (page.Media).Where(item => item.Kind == ExtractedMediaKind.Image).RequireSingle();
        Ensure.Must(image.Url.AbsoluteUri).Be("https://example.org/images/logo.png");
        Ensure.Must(image.AltText).Be("Hearth logo");
        Ensure.Must(image.Width).Be(320);
        Ensure.Must(image.Height).Be(120);

        var video = (page.Media).Where(item => item.Kind == ExtractedMediaKind.Video).RequireSingle();
        Ensure.Must(video.Url.AbsoluteUri).Be("https://example.org/videos/demo.mp4");
        Ensure.Must(video.ThumbnailUrl).Be("https://example.org/images/poster.jpg");
        Ensure.Must(video.Title).Be("Demo");
        Ensure.Must(page.ContentHash).NotBeEmpty();
        Ensure.Must(!Equals(0UL, page.SimHash)).BeTrue();
    }
}
