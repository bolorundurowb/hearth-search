using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using HearthSearch.Core.Configuration;

namespace HearthSearch.Api;

internal sealed class BrowserSessions(IOptions<BrowserOptions> configuration, TimeProvider clock)
{
    internal static readonly object ActorKey = new();
    private sealed record Session(string Name, string Role, DateTimeOffset Expires);
    public sealed record Credentials(string Name, string Key);

    private readonly BrowserOptions options = configuration.Value;
    private readonly Dictionary<string, Session> sessions = new(StringComparer.Ordinal);
    private readonly Lock gate = new();

    public void Map(WebApplication app, RouteGroupBuilder admin, string source)
    {
        var access = app.MapGroup("/api").AddEndpointFilter((context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return next(context);
        });
        access.MapGet("/access", () => new
        {
            source, options.RequireSignIn, accounts = options.Users.Length > 0 || options.RequireSignIn
        });
        access.MapPost("/session", SignIn).WithMetadata(new RequestSizeLimitAttribute(4096))
            .RequireRateLimiting("sign-in");
        access.MapDelete("/session", (HttpContext context) =>
        {
            lock (gate) sessions.Remove(context.Request.Headers.Authorization.ToString());
            return Results.NoContent();
        });
        admin.MapDelete("/sessions/{name}", (string name) =>
        {
            lock (gate)
            {
                foreach (var key in sessions.Where(pair => pair.Value.Name == name).Select(pair => pair.Key).ToArray())
                    sessions.Remove(key);
            }
            return Results.NoContent();
        });
    }

    private static bool Matches(string supplied, string expected) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(expected));

    private IResult SignIn(Credentials input)
    {
        var account = options.Users.FirstOrDefault(user => user.Name == input.Name);
        var expected = input.Name == "admin" ? options.AdminToken : account?.Key;
        if (expected == null || string.IsNullOrEmpty(input.Key) || !Matches(input.Key, expected))
            return Results.Unauthorized();

        lock (gate)
        {
            var now = clock.GetUtcNow();
            foreach (var key in sessions.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToArray())
                sessions.Remove(key);
            if (sessions.Count >= 1024) return Results.StatusCode(429);
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var session = new Session(input.Name, account?.Role ?? "operator", now.AddMinutes(15));
            sessions.Add("Bearer " + token, session);
            return Results.Ok(new { token, session.Name, session.Role, session.Expires });
        }
    }

    public ValueTask<object?> Search(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        Authorise(context, next, false);

    public ValueTask<object?> Operator(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        Authorise(context, next, true);

    private ValueTask<object?> Authorise(EndpointFilterInvocationContext context, EndpointFilterDelegate next, bool management)
    {
        var http = context.HttpContext;
        http.Response.Headers.CacheControl = "no-store";
        var auth = http.Request.Headers.Authorization.ToString();
        if (auth.Length == 0 && !management && !options.RequireSignIn) return next(context);
        if (options.AdminToken != null && Matches(auth, "Bearer " + options.AdminToken)) return next(context);

        lock (gate)
        {
            if (!sessions.TryGetValue(auth, out var session) || session.Expires <= clock.GetUtcNow())
                return ValueTask.FromResult<object?>(Results.Unauthorized());
            if (management && session.Role != "operator")
                return ValueTask.FromResult<object?>(Results.StatusCode(403));
            if (management) http.Items[ActorKey] = session.Name;
        }
        return next(context);
    }
}
