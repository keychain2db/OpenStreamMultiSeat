using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Scalar.AspNetCore;

namespace OpenStreamMS.Tests;

public sealed class OpenApiCompatibilityTests
{
    [Fact]
    public async Task GeneratesDocumentAndServesScalarReference()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddOpenApi(options => options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info.Title = "OpenStreamMS API";
            return Task.CompletedTask;
        }));

        await using var app = builder.Build();
        app.MapOpenApi();
        app.MapScalarApiReference();
        app.MapGet("/api/example", () => new Example("Apollo", [60, 120]));
        await app.StartAsync();

        using var client = app.GetTestClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json"));
        var root = document.RootElement;
        Assert.Equal("OpenStreamMS API", root.GetProperty("info").GetProperty("title").GetString());
        Assert.True(root.GetProperty("paths").GetProperty("/api/example").TryGetProperty("get", out _));

        var reference = await client.GetStringAsync("/scalar/v1");
        Assert.Contains("scalar", reference, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record Example(string Transport, int[] RefreshRates);
}
