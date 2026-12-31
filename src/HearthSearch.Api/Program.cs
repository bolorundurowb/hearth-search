using Microsoft.AspNetCore.Builder;

namespace HearthSearch.Api;

public static class Program
{
    public static void Main(string[] args) => BuildApplication(args).Run();

    public static WebApplication BuildApplication(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddHealthChecks();

        var app = builder.Build();
        app.MapHealthChecks("/health/live");

        return app;
    }
}
