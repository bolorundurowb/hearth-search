using System.Diagnostics;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Diagnostics;
using HearthSearch.Core.Indexing;
using HearthSearch.Core.Search;
using Lucene.Net.Analysis;
using Lucene.Net.Search;

namespace HearthSearch.Search;

public sealed class SearchService : ISearchService
{
    internal const string LocalSource = "local";
    private const int MaximumPage = 100;

    // Document IDs break ties, so the order does not depend on how Lucene lays out its segments.
    internal static readonly Sort StableOrder = new(
        SortField.FIELD_SCORE, new SortField(IndexFields.Id, SortFieldType.STRING));



    private static readonly HashSet<string> WebFields =
        [IndexFields.Title, IndexFields.Url, IndexFields.Body, IndexFields.Favicon];

    private readonly ISearcherSource source;
    private readonly SearchOptions options;
    private readonly Analyzer analyzer;
    private readonly SearchQueryBuilder queryBuilder;
    private readonly SnippetGenerator snippets;
    private readonly SpellingSuggester spelling;
    private readonly AutocompleteProvider autocomplete;
    private readonly BackgroundIndex<SuggestionIndex> suggestions;
    private readonly BackgroundIndex<PhraseIndex>? phrases;
    private readonly MediaRetriever mediaRetriever;
    private readonly CandidateReranker reranker;
    private readonly QueryCache cache;
    private readonly QueryHistory history = new();
    private readonly SemaphoreSlim queryGate;

    public SearchService(ISearcherSource source, SearchOptions options, TimeProvider timeProvider)
    {
        var errors = options.Validate().ToArray();
        if (errors.Length > 0)
            throw new ArgumentException(string.Join(" ", errors), nameof(options));

        this.source = source;
        this.options = options;
        analyzer = source.Analyzer;
        var safeSearch = new SafeSearchPolicy(analyzer, options);
        queryBuilder = new SearchQueryBuilder(analyzer, safeSearch, options.ProximityBoost);
        snippets = new SnippetGenerator(analyzer);
        spelling = new SpellingSuggester(analyzer, safeSearch);
        autocomplete = new AutocompleteProvider(analyzer, safeSearch);
        suggestions = new BackgroundIndex<SuggestionIndex>("search.suggestions.build", activity =>
        {
            var built = source.Search((searcher, generation) => (SuggestionIndex.Build(searcher.IndexReader,
                AutocompleteProvider.VocabularyFields, options.SuggestionVocabularyLimit, CancellationToken.None), generation),
                CancellationToken.None);
            activity?.SetTag("search.suggestions.terms", built.Item1.Count);
            activity?.SetTag("search.suggestions.bytes", built.Item1.SizeInBytes);
            return built;
        });
        if (options.SuggestionPageLimit > 0)
        {
            phrases = new BackgroundIndex<PhraseIndex>("search.phrases.build", activity =>
            {
                var built = PhraseIndex.Build(source, options.SuggestionPageLimit,
                    new PopularityDecay(options.SuggestionHalfLifeDays, timeProvider.GetUtcNow()));
                activity?.SetTag("search.phrases.count", built.Index.Count);
                return built;
            });
        }

        mediaRetriever = new MediaRetriever(analyzer, safeSearch);
        reranker = new CandidateReranker(options, timeProvider);
        cache = new QueryCache(options.CacheCapacity, options.CacheDuration, timeProvider);
        queryGate = new SemaphoreSlim(options.MaximumConcurrentQueries);
    }

    public async Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        ValidateLength(request.Query);
        if (string.IsNullOrWhiteSpace(request.Query))
            throw new ArgumentException("A query is required.", nameof(request));
        if (request.Page is < 1 or > MaximumPage)
            throw new ArgumentException($"Page must be between 1 and {MaximumPage}.", nameof(request));
        if (!Enum.IsDefined(request.Type))
            throw new ArgumentException("The search type is not supported.", nameof(request));

        long started = Stopwatch.GetTimestamp();
        using var activity = HearthSearchTelemetry.ActivitySource.StartActivity("search.query");
        var query = ParsedQuery.Parse(request.Query);
        int page = request.Type == SearchType.Web ? request.Page : 1;
        var key = new QueryCacheKey(query.ToString(), request.Type, page, request.SafeSearch,
            request.Language?.Trim().ToLowerInvariant(), request.PrivacyScope, LocalSource, request.Filters);

        var response = await RunAsync(() => source.Search((searcher, generation) =>
        {
            if (cache.TryGet(generation, key, out var cached))
                return cached with { Cached = true };
            var computed = Execute(searcher, generation, request with { Page = page }, query, cancellationToken);
            cache.Set(generation, key, computed);
            return computed;
        }, cancellationToken), cancellationToken).ConfigureAwait(false);

        if (request.PrivacyScope is not null && page == 1 && response.Total > 0)
            history.Record(request.PrivacyScope, key.Query);

        activity?.SetTag("search.type", request.Type.ToString());
        activity?.SetTag("search.cached", response.Cached);
        return response with
        {
            Query = request.Query,
            TookMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
        };
    }

    public async Task<IReadOnlyList<string>> SuggestAsync(SuggestionRequest request, CancellationToken cancellationToken)
    {
        ValidateLength(request.Query);
        string prefix = request.Query.TrimStart();
        if (prefix.Length == 0)
            return [];

        var recent = history.Find(request.PrivacyScope, prefix);
        return await RunAsync(() => source.Search(
            (searcher, generation) => autocomplete.Suggest(
                searcher, suggestions.Get(generation), phrases?.Get(generation), prefix, recent, request.SafeSearch, cancellationToken),
            cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    internal static string? WebUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? url
            : null;

    private SearchResponse Execute(
        IndexSearcher searcher, long generation, SearchRequest request, ParsedQuery parsed, CancellationToken cancellationToken)
    {
        string? mediaKind = request.Type switch
        {
            SearchType.Images => IndexFields.ImageKind,
            SearchType.Videos => IndexFields.VideoKind,
            _ => null,
        };

        string? didYouMean = spelling.Suggest(searcher.IndexReader, parsed, request.SafeSearch, cancellationToken);
        var query = queryBuilder.Build(parsed, mediaKind, request.SafeSearch, request.Language, request.Filters);
        if (query is null)
            return Response([], 0, false);

        cancellationToken.ThrowIfCancellationRequested();
        var matches = searcher.Search(
            query, null, options.CandidateCount, StableOrder, doDocScores: true, doMaxScore: false);
        bool capped = matches.TotalHits > options.CandidateCount;

        if (mediaKind is not null)
        {
            var media = mediaRetriever.Retrieve(
                searcher, matches.ScoreDocs, parsed, mediaKind, request.SafeSearch, cancellationToken);
            var returned = media.Take(options.MediaResultLimit).ToArray();
            return Response(returned, returned.Length, capped || media.Count > returned.Length);
        }

        var ranked = reranker.Rerank(searcher, matches.ScoreDocs, cancellationToken);
        if (options.NearDuplicateDistance >= 0)
        {
            var hashes = new HashSet<string>(StringComparer.Ordinal);
            var fingerprints = new List<ulong>();

            ranked = ranked.Where(candidate =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                string? hash = candidate.ContentHash;
                ulong? fingerprint = candidate.SimHash;
                if (hash is not null && hashes.Contains(hash) ||
                    fingerprint is ulong bits && fingerprints.Any(existing =>
                        System.Numerics.BitOperations.PopCount(existing ^ bits) <= options.NearDuplicateDistance))
                    return false;
                if (hash is not null) hashes.Add(hash);
                if (fingerprint is ulong retained) fingerprints.Add(retained);
                return true;
            }).ToArray();
        }
        if (options.DomainResultLimit > 0 && request.Filters?.Domain is null &&
            !parsed.Clauses.Any(c => c.Kind == QueryClauseKind.Site && !c.Excluded))
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            ranked = ranked.OrderBy(candidate =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                string host = candidate.Host;
                int count = counts.GetValueOrDefault(host);
                counts[host] = count + 1;
                return count >= options.DomainResultLimit;
            }).ToArray();
        }
        var terms = parsed.TextClauses(excluded: false)
            .SelectMany(clause => TextAnalysis.Terms(analyzer, clause.Value))
            .ToHashSet(StringComparer.Ordinal);
        var hits = new List<SearchHit>();
        foreach (var candidate in ranked.Skip((request.Page - 1) * options.PageSize).Take(options.PageSize))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var document = searcher.Doc(candidate.DocId, WebFields);
            string url = document.Get(IndexFields.Url);
            hits.Add(new WebHit(document.Get(IndexFields.Title), url, DisplayUrl(url),
                WebUrl(document.Get(IndexFields.Favicon)), snippets.Generate(document.Get(IndexFields.Body), terms),
                candidate.Score, LocalSource));
        }

        return Response(hits, ranked.Count, capped);

        SearchResponse Response(IReadOnlyList<SearchHit> results, int total, bool totalIsCapped) => new(
            request.Query, request.Type, request.Page, mediaKind is null ? options.PageSize : results.Count,
            total, totalIsCapped, results, didYouMean, generation, Cached: false, TookMs: 0);
    }

    private async Task<TResult> RunAsync<TResult>(Func<TResult> query, CancellationToken cancellationToken)
    {
        await queryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(query, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            queryGate.Release();
        }
    }

    private void ValidateLength(string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Length > options.MaximumQueryLength)
            throw new ArgumentException($"The query must not exceed {options.MaximumQueryLength} characters.", nameof(query));
    }

    private static string DisplayUrl(string url)
    {
        var uri = new Uri(url);
        return uri.Authority + uri.AbsolutePath.TrimEnd('/');
    }
}
