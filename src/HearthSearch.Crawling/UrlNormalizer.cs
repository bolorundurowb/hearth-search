using HearthSearch.Core.Crawling;

namespace HearthSearch.Crawling;

public sealed class UrlNormalizer : IUrlNormalizer
{
    private static readonly HashSet<string> TrackingParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "fbclid",
        "gclid",
        "dclid",
        "msclkid",
        "mc_cid",
        "mc_eid",
        "igshid",
        "ref",
        "ref_src",
    };

    public Uri? Normalize(string rawUrl, Uri? baseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return null;
        }

        Uri? parsed;
        if (baseUrl is not null)
        {
            if (!Uri.TryCreate(baseUrl, rawUrl.Trim(), out parsed))
            {
                return null;
            }
        }
        else if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out parsed))
        {
            return null;
        }

        if (!parsed.IsAbsoluteUri)
        {
            return null;
        }

        string scheme = parsed.Scheme.ToLowerInvariant();
        if (scheme != Uri.UriSchemeHttp && scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        if (parsed.UserInfo.Length > 0)
        {
            return null;
        }

        string host = parsed.IdnHost.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(host))
        {
            return null;
        }

        int port = parsed.Port;
        bool isDefaultPort = (scheme == Uri.UriSchemeHttp && port == 80) ||
                             (scheme == Uri.UriSchemeHttps && port == 443);

        string path = string.IsNullOrEmpty(parsed.AbsolutePath) ? "/" : parsed.AbsolutePath;
        string query = NormalizeQuery(parsed.Query);

        var builder = new UriBuilder
        {
            Scheme = scheme,
            Host = host,
            Port = isDefaultPort ? -1 : port,
            Path = path,
            Query = query,
            Fragment = string.Empty,
        };

        return builder.Uri;
    }

    private static string NormalizeQuery(string rawQuery)
    {
        if (string.IsNullOrEmpty(rawQuery) || rawQuery == "?")
        {
            return string.Empty;
        }

        string trimmed = rawQuery.StartsWith('?') ? rawQuery[1..] : rawQuery;
        var pairs = new List<(string Key, string Value, string Raw)>();

        foreach (string segment in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equalsIndex = segment.IndexOf('=');
            string key = equalsIndex >= 0 ? segment[..equalsIndex] : segment;
            string value = equalsIndex >= 0 ? segment[(equalsIndex + 1)..] : string.Empty;

            if (IsTrackingParameter(key))
            {
                continue;
            }

            pairs.Add((key, value, segment));
        }

        if (pairs.Count == 0)
        {
            return string.Empty;
        }

        pairs.Sort((left, right) =>
        {
            int byKey = string.CompareOrdinal(left.Key, right.Key);
            return byKey != 0 ? byKey : string.CompareOrdinal(left.Value, right.Value);
        });

        return string.Join('&', pairs.Select(pair => pair.Raw));
    }

    private static bool IsTrackingParameter(string key) =>
        key.StartsWith("utm_", StringComparison.OrdinalIgnoreCase) || TrackingParameters.Contains(key);
}
