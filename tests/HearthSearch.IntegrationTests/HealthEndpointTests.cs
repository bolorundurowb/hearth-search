using System.Net;
using HearthSearch.Api;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using OmniAssert;

namespace HearthSearch.IntegrationTests;

public sealed class HealthEndpointTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("hearth-health-").FullName;

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    public async Task HealthEndpointReportsHealthy(string path)
    {
        await using var app = Program.BuildApplication(["--Indexing:Path", Path.Combine(directory, "index"), "--urls", "http://127.0.0.1:0", "--Database:Path", Path.Combine(directory, "hearth.db")]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(timeout.Token);

        var server = app.Services.GetRequiredService<IServer>();
        var address = (server.Features.Get<IServerAddressesFeature>()!.Addresses).RequireSingle();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        using var response = await client.GetAsync(path, timeout.Token);

        Ensure.Must(response.StatusCode).Be(HttpStatusCode.OK);
        Ensure.Must(await response.Content.ReadAsStringAsync(timeout.Token)).Be("Healthy");
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
