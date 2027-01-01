using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

/// <summary>
/// Serves an endless linked site on several loopback addresses. Each address is a separate crawl host,
/// so the crawler's normal per-host limits stay in force during a measurement.
/// </summary>
internal sealed class SyntheticSite : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly string[] vocabulary;
    private readonly ConcurrentQueue<(string Marker, long Served)> recent = new();
    private readonly ConcurrentDictionary<string, byte> served = new();

    public IReadOnlyList<string> Hosts { get; }
    public IReadOnlyList<Uri> Seeds { get; }
    public IReadOnlyCollection<string> ServedUrls => served.Keys.ToArray();
    public int ServedCount => served.Count;

    public SyntheticSite(int hostCount, string[] vocabulary)
    {
        this.vocabulary = vocabulary;
        Hosts = Enumerable.Range(1, hostCount).Select(i => $"127.0.1.{i}").ToArray();
        int port = FreePort();
        Seeds = Hosts.Select(host => new Uri($"http://{host}:{port}/page/1")).ToArray();

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            foreach (string host in Hosts)
                options.Listen(IPAddress.Parse(host), port);
        });
        app = builder.Build();
        app.MapGet("/page/{number:int}", (int number, HttpContext context) =>
        {
            string marker = Marker(context.Request.Host.Host, number);
            string html = Page(number, marker);
            context.Response.OnCompleted(() =>
            {
                if (served.TryAdd($"http://{context.Request.Host}/page/{number}", 0))
                    recent.Enqueue((marker, Stopwatch.GetTimestamp()));
                return Task.CompletedTask;
            });
            return Results.Content(html, "text/html");
        });
    }

    public Task StartAsync(CancellationToken token) => app.StartAsync(token);

    /// <summary>Returns the newest served page and discards older ones.</summary>
    public (string Marker, long Served)? TakeNewest()
    {
        (string, long)? newest = null;
        while (recent.TryDequeue(out var item))
            newest = item;
        return newest;
    }

    private string Page(int number, string marker)
    {
        var random = new Random(HashCode.Combine(number, marker.Length));
        string Words(int count) => string.Join(' ', Enumerable.Range(0, count)
            .Select(_ => vocabulary[(int)(vocabulary.Length * Math.Pow(random.NextDouble(), 3))]));
        string links = string.Concat(new[] { number * 2, number * 2 + 1 }
            .Select(next => $"<a href='/page/{next}'>{Words(2)}</a> "));
        return $"<!doctype html><html lang='en'><title>{Words(5)}</title><h1>{Words(4)}</h1>" +
            $"<p>{marker} {Words(300)}</p><img src='/image/{number}.png' alt='{Words(3)}'>{links}</html>";
    }

    private static string Marker(string host, int number) => $"marker{host.Split('.')[^1]}x{number}";

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync() => await app.DisposeAsync();
}
