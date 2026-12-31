using System.Net;
using System.Net.Http.Headers;
using HearthSearch.Core.Configuration;
using HearthSearch.Core.Crawling;

namespace HearthSearch.Crawling;

public sealed class CrawlHttpFetcher : ICrawlFetcher
{
    private readonly HttpClient httpClient;
    private readonly CrawlingOptions options;
    private readonly DestinationValidator destinationValidator;
    private readonly RobotsPolicy robotsPolicy;
    private readonly HostRateLimiter rateLimiter;
    private readonly TimeProvider timeProvider;

    public CrawlHttpFetcher(
        HttpClient httpClient,
        CrawlingOptions options,
        DestinationValidator destinationValidator,
        RobotsPolicy robotsPolicy,
        HostRateLimiter rateLimiter,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(destinationValidator);
        ArgumentNullException.ThrowIfNull(robotsPolicy);
        ArgumentNullException.ThrowIfNull(rateLimiter);
        ArgumentNullException.ThrowIfNull(timeProvider);

        this.httpClient = httpClient;
        this.options = options;
        this.destinationValidator = destinationValidator;
        this.robotsPolicy = robotsPolicy;
        this.rateLimiter = rateLimiter;
        this.timeProvider = timeProvider;
    }

    public async Task<FetchResult> FetchAsync(FetchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        Uri currentUrl = request.Url;
        int redirects = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (request.Scope is not null && !request.Scope.Allows(currentUrl))
            {
                return new FetchResult(
                    FetchOutcome.BlockedByPolicy, currentUrl, Error: "Destination is outside the configured crawl scope.");
            }

            var destination = await destinationValidator.ValidateAsync(currentUrl, cancellationToken)
                .ConfigureAwait(false);
            if (!destination.IsAllowed)
            {
                return new FetchResult(FetchOutcome.BlockedByPolicy, currentUrl, Error: destination.Reason);
            }

            var robots = await robotsPolicy.EvaluateAsync(currentUrl, cancellationToken).ConfigureAwait(false);
            if (!robots.IsAllowed)
            {
                return new FetchResult(FetchOutcome.BlockedByRobots, currentUrl, Error: "Disallowed by robots.txt.");
            }

            using var slot = await rateLimiter.AcquireAsync(
                currentUrl.IdnHost, robots.CrawlDelay, cancellationToken).ConfigureAwait(false);

            using var message = new HttpRequestMessage(HttpMethod.Get, currentUrl);
            message.Headers.TryAddWithoutValidation("User-Agent", options.UserAgent);
            if (redirects == 0)
            {
                if (!string.IsNullOrWhiteSpace(request.ETag))
                {
                    message.Headers.TryAddWithoutValidation("If-None-Match", request.ETag);
                }

                if (request.IfModifiedSince is not null)
                {
                    message.Headers.IfModifiedSince = request.IfModifiedSince;
                }
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(options.RequestTimeout);

            HttpResponseMessage response;
            try
            {
                response = await httpClient.SendAsync(
                    message, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return new FetchResult(FetchOutcome.TransientError, currentUrl, Error: "Request timed out.");
            }
            catch (HttpRequestException exception)
            {
                return new FetchResult(FetchOutcome.TransientError, currentUrl, Error: exception.Message);
            }

            using (response)
            {
                int statusCode = (int)response.StatusCode;

                if (IsRedirect(response.StatusCode) && response.Headers.Location is { } location)
                {
                    if (redirects >= options.MaximumRedirects)
                    {
                        return new FetchResult(
                            FetchOutcome.TooManyRedirects, currentUrl, statusCode,
                            Error: $"Exceeded maximum redirect limit of {options.MaximumRedirects}.");
                    }

                    if (!Uri.TryCreate(currentUrl, location, out var nextUrl))
                    {
                        return new FetchResult(
                            FetchOutcome.PermanentError, currentUrl, statusCode,
                            Error: "Redirect response contained an invalid Location header.");
                    }

                    currentUrl = nextUrl;
                    redirects++;
                    continue;
                }

                string? etag = response.Headers.ETag?.ToString();
                DateTimeOffset? lastModified = response.Content.Headers.LastModified;
                string? contentType = response.Content.Headers.ContentType?.MediaType;

                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    return new FetchResult(
                        FetchOutcome.NotModified, currentUrl, statusCode, contentType,
                        ETag: etag, LastModified: lastModified);
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests ||
                    response.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    return new FetchResult(
                        FetchOutcome.RateLimited, currentUrl, statusCode, contentType,
                        RetryAfter: ParseRetryAfter(response.Headers.RetryAfter),
                        Error: $"Server returned {(int)response.StatusCode}.");
                }

                if (statusCode >= 500)
                {
                    return new FetchResult(
                        FetchOutcome.TransientError, currentUrl, statusCode, contentType,
                        Error: $"Server error {statusCode}.");
                }

                if (statusCode < 200 || statusCode >= 300)
                {
                    return new FetchResult(
                        FetchOutcome.PermanentError, currentUrl, statusCode, contentType,
                        Error: $"HTTP status {statusCode}.");
                }

                if (response.Content.Headers.ContentLength is { } declaredLength &&
                    declaredLength > options.MaximumResponseBytes)
                {
                    return new FetchResult(
                        FetchOutcome.TooLarge, currentUrl, statusCode, contentType,
                        Error: $"Response Content-Length {declaredLength} exceeds limit of {options.MaximumResponseBytes} bytes.");
                }

                var body = await ReadBoundedBodyAsync(response.Content, timeoutCts.Token).ConfigureAwait(false);
                if (body is null)
                {
                    return new FetchResult(
                        FetchOutcome.TooLarge, currentUrl, statusCode, contentType,
                        Error: $"Response body exceeded limit of {options.MaximumResponseBytes} bytes.");
                }

                return new FetchResult(
                    FetchOutcome.Ok, currentUrl, statusCode, contentType, body, etag, lastModified);
            }
        }
    }

    private async Task<byte[]?> ReadBoundedBodyAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var bufferStream = new MemoryStream();
        byte[] chunk = new byte[16 * 1024];
        long total = 0;

        while (true)
        {
            int read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return bufferStream.ToArray();
            }

            total += read;
            if (total > options.MaximumResponseBytes)
            {
                return null;
            }

            bufferStream.Write(chunk, 0, read);
        }
    }

    private TimeSpan? ParseRetryAfter(RetryConditionHeaderValue? header)
    {
        if (header is null)
        {
            return null;
        }

        if (header.Delta is { } delta)
        {
            return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
        }

        if (header.Date is { } date)
        {
            var delay = date - timeProvider.GetUtcNow();
            return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
        }

        return null;
    }

    private static bool IsRedirect(HttpStatusCode statusCode) => statusCode is
        HttpStatusCode.MovedPermanently or
        HttpStatusCode.Found or
        HttpStatusCode.SeeOther or
        HttpStatusCode.TemporaryRedirect or
        HttpStatusCode.PermanentRedirect;
}
