namespace HearthSearch.Core.Configuration;

public sealed class BrowserOptions : IValidatableOptions
{
    public const int MaximumAnalyticsRetentionDays = 365;

    public bool RequireSignIn { get; set; }
    public BrowserUser[] Users { get; set; } = [];
    public bool HasOperator => AdminToken != null || Users.Any(user => user.Role == "operator");
    public string? AdminToken { get; set; }
    public bool ClickMetrics { get; set; }

    /// <summary>
    /// Keeps daily search totals for administrators. Nothing is collected when this is off.
    /// </summary>
    public bool SearchAnalytics { get; set; }

    /// <summary>
    /// UTC days of search totals to keep, including today.
    /// </summary>
    public int AnalyticsRetentionDays { get; set; } = 30;

    public Engine[] Engines { get; set; } = [];
    public Uri? Gateway { get; set; }
    public bool AllowForwarding { get; set; }
    public int TimeoutMs { get; set; } = 1500;
    public int LiveConcurrency { get; set; } = 4;

    public IEnumerable<string> Validate()
    {
        if (AdminToken != null && (AdminToken.Trim().Length < 32 || AdminToken.Trim() != AdminToken))
            yield return "Browser:AdminToken must have at least 32 characters without surrounding whitespace.";
        if (Users.Length > 256 || Users.Select(user => user.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Users.Length ||
            Users.Any(user => user.Name.Length is 0 or > 64 || user.Name.Equals("admin", StringComparison.OrdinalIgnoreCase) ||
                !user.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ||
                user.Role is not ("search-only" or "operator") || user.Key.Length is < 32 or > 256 ||
                user.Key.Any(char.IsWhiteSpace) || user.Key == AdminToken) ||
            Users.Select(user => user.Key).Distinct().Count() != Users.Length)
            yield return "Configure up to 256 distinct accounts, valid roles and unique access keys of 32–256 characters.";
        if (RequireSignIn && !HasOperator)
            yield return "Private search requires an operator account or Browser:AdminToken.";
        if (AnalyticsRetentionDays is < 1 or > MaximumAnalyticsRetentionDays)
            yield return $"Browser:AnalyticsRetentionDays must be between 1 and {MaximumAnalyticsRetentionDays}.";
        if (AllowForwarding && (Gateway is not { IsAbsoluteUri: true, Scheme: "https", AbsolutePath: "/", UserInfo: "", Query: "", Fragment: "" }))
            yield return "Browser:Gateway must be an authorised HTTPS origin when forwarding is enabled.";
        if (AllowForwarding && (Engines.Length is 0 or > 32 || Engines.Select(e => e.Name).Distinct().Count() != Engines.Length ||
            Engines.Any(e => string.IsNullOrWhiteSpace(e.Name) || e.Name == "local" ||
                !e.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-') ||
                string.IsNullOrWhiteSpace(e.Web) || new[] { e.Web, e.Images, e.Videos }.Any(x => x != null &&
                    (string.IsNullOrWhiteSpace(x) || x.Contains(','))))))
            yield return "Configure distinct named engines with a single engine identifier per supported category.";
        if (TimeoutMs is < 100 or > 10000 || LiveConcurrency is < 1 or > 64)
            yield return "Use 100–10000 ms and 1–64 concurrent gateway searches.";
    }
}

public sealed class BrowserUser
{
    public string Name { get; set; } = "";
    public string Key { get; set; } = "";
    public string Role { get; set; } = "";
}

public sealed class Engine
{
    public string Name { get; set; } = "";
    public string Web { get; set; } = "";
    public string? Images { get; set; }
    public string? Videos { get; set; }

    public string? For(Search.SearchType type) => type switch
    {
        Search.SearchType.Web => Web,
        Search.SearchType.Images => Images,
        _ => Videos
    };
}
