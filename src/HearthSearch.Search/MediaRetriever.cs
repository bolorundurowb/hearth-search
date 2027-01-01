using System.Text.Json;
using HearthSearch.Core.Indexing;
using HearthSearch.Core.Search;
using Lucene.Net.Analysis;
using Lucene.Net.Search;

namespace HearthSearch.Search;

// The index stores media with its page. Matching pages are retrieved first, then their items are filtered and scored.
internal sealed class MediaRetriever(Analyzer analyzer, SafeSearchPolicy safeSearch)
{
    private const int MaximumItemsPerPage = 200;

    private static readonly HashSet<string> LoadedFields = [IndexFields.Url, IndexFields.MediaMetadata];

    public IReadOnlyList<SearchHit> Retrieve(
        IndexSearcher searcher, ScoreDoc[] pages, ParsedQuery query, string kind, bool safe, CancellationToken cancellationToken)
    {
        string[] wanted = QueryTerms(query, excluded: false).SelectMany(terms => terms).Distinct().ToArray();
        string[][] unwanted = QueryTerms(query, excluded: true).ToArray();
        var fileTypes = query.Clauses.Where(clause => clause.Kind == QueryClauseKind.FileType).ToLookup(
            clause => clause.Excluded, clause => clause.Value);

        var results = new List<SearchHit>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var page in pages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var document = searcher.Doc(page.Doc, LoadedFields);
            string pageUrl = document.Get(IndexFields.Url);
            foreach (string metadata in document.GetValues(IndexFields.MediaMetadata).Take(MaximumItemsPerPage))
            {
                var media = JsonSerializer.Deserialize<IndexedMedia>(metadata)!;
                if (!string.Equals(media.Kind, kind, StringComparison.OrdinalIgnoreCase) ||
                    SearchService.WebUrl(media.Url) is not { } source ||
                    !MatchesFileType(source, fileTypes) ||
                    (safe && !safeSearch.AllowsUrl(source)))
                    continue;

                string[] terms = TextAnalysis.Terms(analyzer, $"{media.Title} {media.AltText}");
                if (unwanted.Any(sequence => TextAnalysis.ContainsSequence(terms, sequence)) || !seen.Add(source))
                    continue;

                // An item whose own text matches outranks other items on the same page.
                double matched = wanted.Length == 0 ? 0 : (double)wanted.Count(terms.Contains) / wanted.Length;
                results.Add(CreateHit(media, source, pageUrl, page.Score * (1 + matched)));
            }
        }

        // The sort is stable, so equal scores keep page order and then item order.
        return results.OrderByDescending(hit => hit.Score).ToArray();
    }

    private IEnumerable<string[]> QueryTerms(ParsedQuery query, bool excluded) => query.TextClauses(excluded)
        .Select(clause => TextAnalysis.Terms(analyzer, clause.Value))
        .Where(terms => terms.Length > 0);

    private static bool MatchesFileType(string url, ILookup<bool, string> fileTypes)
    {
        string extension = Path.GetExtension(new Uri(url).AbsolutePath).TrimStart('.').ToLowerInvariant();
        return !fileTypes[true].Contains(extension) && (!fileTypes[false].Any() || fileTypes[false].Contains(extension));
    }

    private static SearchHit CreateHit(IndexedMedia media, string source, string pageUrl, double score)
    {
        string? thumbnail = SearchService.WebUrl(media.ThumbnailUrl);
        if (string.Equals(media.Kind, IndexFields.ImageKind, StringComparison.OrdinalIgnoreCase))
        {
            return new ImageHit(source, thumbnail ?? source, media.AltText ?? media.Title ?? string.Empty,
                media.Width, media.Height, pageUrl, score, SearchService.LocalSource);
        }

        return new VideoHit(source, IndexFields.VideoKind, thumbnail, media.Title ?? media.AltText ?? string.Empty,
            media.DurationSeconds, pageUrl, score, SearchService.LocalSource);
    }
}
