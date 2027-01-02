using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using HearthSearch.Core.Configuration;

namespace HearthSearch.Crawling;

public sealed record RobotsDecision(bool IsAllowed, TimeSpan? CrawlDelay);

public sealed class RobotsRules
{
    public static RobotsRules AllowAll { get; } = new([], null);
    public static RobotsRules DisallowAll { get; } = new([new Rule(false, "/")], null);

    private readonly IReadOnlyList<Rule> rules;

    private RobotsRules(IReadOnlyList<Rule> rules, TimeSpan? crawlDelay)
    {
        this.rules = rules;
        CrawlDelay = crawlDelay;
    }

    public TimeSpan? CrawlDelay { get; }

    public RobotsDecision Evaluate(Uri url)
    {
        string pathAndQuery = url.PathAndQuery;
        Rule? best = null;

        foreach (var rule in rules)
        {
            if (!Matches(pathAndQuery, rule.Pattern))
            {
                continue;
            }

            if (best is null ||
                rule.Pattern.Length > best.Pattern.Length ||
                (rule.Pattern.Length == best.Pattern.Length && rule.Allow && !best.Allow))
            {
                best = rule;
            }
        }

        return new RobotsDecision(best?.Allow ?? true, CrawlDelay);
    }

    public static RobotsRules Parse(string content, string userAgent)
    {
        string token = ExtractProductToken(userAgent);
        var groups = new List<(List<string> Agents, List<Rule> Rules, TimeSpan? CrawlDelay)>();

        List<string> currentAgents = [];
        List<Rule> currentRules = [];
        TimeSpan? currentDelay = null;
        bool seenDirectiveInGroup = false;

        foreach (string rawLine in content.Split('\n'))
        {
            string line = rawLine;
            int commentIndex = line.IndexOf('#');
            if (commentIndex >= 0)
            {
                line = line[..commentIndex];
            }

            line = line.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            int colonIndex = line.IndexOf(':');
            if (colonIndex <= 0)
            {
                continue;
            }

            string field = line[..colonIndex].Trim();
            string value = line[(colonIndex + 1)..].Trim();

            if (field.Equals("user-agent", StringComparison.OrdinalIgnoreCase))
            {
                if (seenDirectiveInGroup)
                {
                    groups.Add((currentAgents, currentRules, currentDelay));
                    currentAgents = [];
                    currentRules = [];
                    currentDelay = null;
                    seenDirectiveInGroup = false;
                }

                if (value.Length > 0)
                {
                    currentAgents.Add(value);
                }
            }
            else if (field.Equals("allow", StringComparison.OrdinalIgnoreCase))
            {
                seenDirectiveInGroup = true;
                if (value.Length > 0)
                {
                    currentRules.Add(new Rule(true, value));
                }
            }
            else if (field.Equals("disallow", StringComparison.OrdinalIgnoreCase))
            {
                seenDirectiveInGroup = true;
                if (value.Length > 0)
                {
                    currentRules.Add(new Rule(false, value));
                }
            }
            else if (field.Equals("crawl-delay", StringComparison.OrdinalIgnoreCase))
            {
                seenDirectiveInGroup = true;
                if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) &&
                    double.IsFinite(seconds) && seconds >= 0)
                {
                    currentDelay = TimeSpan.FromSeconds(seconds);
                }
            }
        }

        if (currentAgents.Count > 0)
        {
            groups.Add((currentAgents, currentRules, currentDelay));
        }

        // Prefer the most specific matching user-agent group; fall back to '*'.
        List<Rule> matchedRules = [];
        TimeSpan? matchedDelay = null;
        int bestSpecificity = -1;

        foreach (var group in groups)
        {
            foreach (string agent in group.Agents)
            {
                int specificity = MatchSpecificity(agent, token);
                if (specificity < 0)
                {
                    continue;
                }

                if (specificity > bestSpecificity)
                {
                    bestSpecificity = specificity;
                    matchedRules = [.. group.Rules];
                    matchedDelay = group.CrawlDelay;
                }
                else if (specificity == bestSpecificity)
                {
                    matchedRules.AddRange(group.Rules);
                    if (group.CrawlDelay is not null && (matchedDelay is null || group.CrawlDelay > matchedDelay))
                    {
                        matchedDelay = group.CrawlDelay;
                    }
                }
            }
        }

        return new RobotsRules(matchedRules, matchedDelay);
    }

    private static string ExtractProductToken(string userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent))
        {
            return string.Empty;
        }

        string trimmed = userAgent.Trim();
        int separator = trimmed.IndexOfAny(['/', ' ', '\t']);
        return separator > 0 ? trimmed[..separator] : trimmed;
    }

    private static int MatchSpecificity(string pattern, string token)
    {
        if (pattern == "*")
        {
            return 0;
        }

        if (token.Length > 0 && token.StartsWith(pattern, StringComparison.OrdinalIgnoreCase))
        {
            return pattern.Length;
        }

        return -1;
    }

    private static bool Matches(string path, string pattern)
    {
        bool anchorEnd = pattern.EndsWith('$');
        string effective = anchorEnd ? pattern[..^1] : pattern;
        return MatchesWildcard(path, 0, effective, 0, anchorEnd);
    }

    private static bool MatchesWildcard(string text, int textIndex, string pattern, int patternIndex, bool anchorEnd)
    {
        while (patternIndex < pattern.Length)
        {
            if (pattern[patternIndex] == '*')
            {
                while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
                {
                    patternIndex++;
                }

                if (patternIndex == pattern.Length)
                {
                    return true;
                }

                for (int next = textIndex; next <= text.Length; next++)
                {
                    if (MatchesWildcard(text, next, pattern, patternIndex, anchorEnd))
                    {
                        return true;
                    }
                }

                return false;
            }

            if (textIndex >= text.Length || text[textIndex] != pattern[patternIndex])
            {
                return false;
            }

            textIndex++;
            patternIndex++;
        }

        return !anchorEnd || textIndex == text.Length;
    }

    private sealed record Rule(bool Allow, string Pattern);
}

public sealed class RobotsPolicy
{
    private const int MaximumRobotsBytes = 512 * 1024;
    private const int MaximumCachedOrigins = 10_000;

    private readonly HttpClient httpClient;
    private readonly CrawlingOptions options;
    private readonly TimeProvider timeProvider;
    private readonly ConcurrentDictionary<string, CachedEntry> cache = new(StringComparer.OrdinalIgnoreCase);

    public RobotsPolicy(HttpClient httpClient, CrawlingOptions options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        this.httpClient = httpClient;
        this.options = options;
        this.timeProvider = timeProvider;
    }

    public async Task<RobotsDecision> EvaluateAsync(Uri url, CancellationToken cancellationToken)
    {
        string origin = $"{url.Scheme}://{url.IdnHost}:{url.Port}";
        var now = timeProvider.GetUtcNow();

        if (cache.TryGetValue(origin, out var cached) && cached.ExpiresAt > now)
        {
            return cached.Rules.Evaluate(url);
        }

        var rules = await FetchRulesAsync(url, cancellationToken).ConfigureAwait(false);
        cache[origin] = new CachedEntry(rules, now + options.RobotsCacheDuration);
        if (cache.Count > MaximumCachedOrigins)
        {
            Trim();
        }

        return rules.Evaluate(url);
    }

    // A public-web crawl keeps finding new origins. Dropped rules are fetched again when needed.
    private void Trim()
    {
        foreach (var entry in cache.ToArray().OrderBy(entry => entry.Value.ExpiresAt).Take(MaximumCachedOrigins / 10))
        {
            cache.TryRemove(entry);
        }
    }

    private async Task<RobotsRules> FetchRulesAsync(Uri url, CancellationToken cancellationToken)
    {
        var robotsUrl = new UriBuilder(url.Scheme, url.IdnHost, url.Port, "/robots.txt").Uri;
        using var request = new HttpRequestMessage(HttpMethod.Get, robotsUrl);
        request.Headers.TryAddWithoutValidation("User-Agent", options.UserAgent);

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(options.RequestTimeout);
            using var response = await httpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);

            int status = (int)response.StatusCode;
            if (status >= 500)
            {
                return RobotsRules.DisallowAll;
            }

            if (status != (int)HttpStatusCode.OK)
            {
                return RobotsRules.AllowAll;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            using var memory = new MemoryStream();
            byte[] buffer = new byte[8192];
            int total = 0;
            while (total < MaximumRobotsBytes)
            {
                int read = await stream.ReadAsync(
                    buffer.AsMemory(0, Math.Min(buffer.Length, MaximumRobotsBytes - total)),
                    timeoutCts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                memory.Write(buffer, 0, read);
                total += read;
            }

            string text = System.Text.Encoding.UTF8.GetString(memory.ToArray());
            return RobotsRules.Parse(text, options.UserAgent);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Transient network failure when fetching robots.txt: treat as disallowed conservatively.
            return RobotsRules.DisallowAll;
        }
    }

    private sealed record CachedEntry(RobotsRules Rules, DateTimeOffset ExpiresAt);
}
