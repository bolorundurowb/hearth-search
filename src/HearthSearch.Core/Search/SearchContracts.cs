using System.Text.Json.Serialization;

namespace HearthSearch.Core.Search;

public enum SearchType
{
    Web,
    Images,
    Videos,
}

/// <param name="PrivacyScope">
/// Identifies whose query this is. Cached responses and query history are never shared between scopes,
/// and history is recorded only when a scope is supplied.
/// </param>
public sealed record SearchRequest(
    string Query,
    SearchType Type = SearchType.Web,
    int Page = 1,
    bool SafeSearch = true,
    string? Language = null,
    string? PrivacyScope = null,
    SearchFilters? Filters = null);

public sealed record SearchFilters(string? Domain, DateOnly? From, DateOnly? To);

public sealed record SuggestionRequest(string Query, bool SafeSearch = true, string? PrivacyScope = null);

/// <param name="Total">Reachable local matches or the current page count when upstream totals are unknown.</param>
/// <param name="TotalIsCapped">Whether the count is limited or covers only the current page.</param>
/// <param name="Generation">Index snapshot that produced the results.</param>
public sealed record SearchResponse(
    string Query,
    SearchType Type,
    int Page,
    int PerPage,
    int Total,
    bool TotalIsCapped,
    IReadOnlyList<SearchHit> Results,
    string? DidYouMean,
    long Generation,
    bool Cached,
    double TookMs)
{
    public bool HasMore { get; init; } = Type == SearchType.Web && (long)Page * PerPage < Total && Page < 100;
}

[JsonDerivedType(typeof(WebHit))]
[JsonDerivedType(typeof(ImageHit))]
[JsonDerivedType(typeof(VideoHit))]
public abstract record SearchHit(double Score, string Source);

/// <param name="Title">Plain text that must be encoded before it is placed in HTML.</param>
/// <param name="Snippet">HTML-encoded text in which the only markup is the mark element.</param>
public sealed record WebHit(
    string Title,
    string Url,
    string DisplayUrl,
    string? Favicon,
    string Snippet,
    double Score,
    string Source) : SearchHit(Score, Source);

public sealed record ImageHit(
    string Src,
    string Thumbnail,
    string Alt,
    int? Width,
    int? Height,
    string PageUrl,
    double Score,
    string Source) : SearchHit(Score, Source);

public sealed record VideoHit(
    string Src,
    string Kind,
    string? Thumbnail,
    string Title,
    int? Duration,
    string PageUrl,
    double Score,
    string Source) : SearchHit(Score, Source);

public interface ISearchService
{
    /// <exception cref="ArgumentException">The query or page is outside the supported limits.</exception>
    Task<SearchResponse> SearchAsync(SearchRequest request, CancellationToken cancellationToken);

    /// <summary>Returns plain-text suggestions that must be encoded before they are placed in HTML.</summary>
    /// <exception cref="ArgumentException">The query is too long.</exception>
    Task<IReadOnlyList<string>> SuggestAsync(SuggestionRequest request, CancellationToken cancellationToken);
}
