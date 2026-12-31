namespace HearthSearch.Core.Crawling;

public sealed record FetchRequest(
    Uri Url,
    string? ETag = null,
    DateTimeOffset? IfModifiedSince = null,
    CrawlScope? Scope = null);

public enum FetchOutcome
{
    Ok,
    NotModified,
    BlockedByRobots,
    BlockedByPolicy,
    TooLarge,
    TooManyRedirects,
    RateLimited,
    TransientError,
    PermanentError,
}

public sealed record FetchResult(
    FetchOutcome Outcome,
    Uri FinalUrl,
    int? StatusCode = null,
    string? ContentType = null,
    byte[]? Content = null,
    string? ETag = null,
    DateTimeOffset? LastModified = null,
    TimeSpan? RetryAfter = null,
    string? Error = null);

public interface ICrawlFetcher
{
    Task<FetchResult> FetchAsync(FetchRequest request, CancellationToken cancellationToken);
}
