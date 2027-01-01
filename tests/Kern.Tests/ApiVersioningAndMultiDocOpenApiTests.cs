using System.Net;
using System.Text.Json;
using Kern.Core;
using Kern.Core.OpenApi;
using Kern.Core.OpenApi.Commands;
using Kern.Core.Routing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class ApiVersioningAndMultiDocOpenApiTests
{
    [Fact]
    public async Task MapApiVersion_EmitsVersionAndRfc8594DeprecationSunsetHeaders_AndFiltersMultiDocOpenApi()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DateTimeOffset deprecatedAt = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset sunsetAt = new(2027, 6, 1, 0, 0, 0, TimeSpan.Zero);

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder =>
            {
                builder.Environment.EnvironmentName = Environments.Development;
                builder.WebHost.UseTestServer();
            },
        };

        options.Packages.Add(new KernOpenApiPackage(static openApi =>
        {
            openApi.DocumentName = "v1";
            openApi.DocumentPath = "/openapi/v1.json";
            openApi.RoutePrefix = "/api";
            openApi.ApiVersion = "v1";
            openApi.Title = "Versioned API";
            openApi.Version = "1.0.0";

            openApi.AddDocument("v2", static v2 =>
            {
                v2.ApiVersion = "v2";
                v2.Version = "2.0.0";
            });
        }));

        options.Routes.Api = endpoints =>
        {
            RouteGroupBuilder v1 = endpoints.MapApiVersion("v1", v =>
            {
                v.DeprecatedAt = deprecatedAt;
                v.SunsetAt = sunsetAt;
                v.SuccessorLink = "/api/v2/status";
            });
            v1.MapGet("/status", static () => Results.Ok(new { version = "v1" })).WithName("api.v1.status");

            RouteGroupBuilder v2 = endpoints.MapApiVersion("v2");
            v2.MapGet("/status", static () => Results.Ok(new { version = "v2" })).WithName("api.v2.status");
        };

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();

        // 1. Deprecated v1 endpoint emits API-Version + RFC 8594 Deprecation, Sunset, and Link headers.
        using HttpResponseMessage v1Resp = await client.GetAsync(new Uri("/api/v1/status", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, v1Resp.StatusCode);
        Assert.Equal("v1", Assert.Single(v1Resp.Headers.GetValues(KernApiVersioningExtensions.ApiVersionHeaderName)));
        Assert.Equal(
            $"@{deprecatedAt.ToUnixTimeSeconds()}",
            Assert.Single(v1Resp.Headers.GetValues(KernApiVersioningExtensions.DeprecationHeaderName)));
        Assert.Equal(
            "Tue, 01 Jun 2027 00:00:00 GMT",
            Assert.Single(v1Resp.Headers.GetValues(KernApiVersioningExtensions.SunsetHeaderName)));
        Assert.Contains(
            "</api/v2/status>; rel=\"successor-version\"",
            v1Resp.Headers.GetValues(KernApiVersioningExtensions.LinkHeaderName));

        // 2. Current v2 endpoint emits API-Version without Deprecation or Sunset headers.
        using HttpResponseMessage v2Resp = await client.GetAsync(new Uri("/api/v2/status", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, v2Resp.StatusCode);
        Assert.Equal("v2", Assert.Single(v2Resp.Headers.GetValues(KernApiVersioningExtensions.ApiVersionHeaderName)));
        Assert.False(v2Resp.Headers.Contains(KernApiVersioningExtensions.DeprecationHeaderName));
        Assert.False(v2Resp.Headers.Contains(KernApiVersioningExtensions.SunsetHeaderName));

        // 3. Multi-document OpenAPI serves separate v1 (deprecated: true) and v2 (not deprecated) docs.
        using HttpResponseMessage v1DocResp = await client.GetAsync(new Uri("/openapi/v1.json", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, v1DocResp.StatusCode);
        using JsonDocument v1Doc = JsonDocument.Parse(await v1DocResp.Content.ReadAsStringAsync(ct));
        Assert.True(v1Doc.RootElement.GetProperty("paths").TryGetProperty("/api/v1/status", out JsonElement v1Path));
        Assert.False(v1Doc.RootElement.GetProperty("paths").TryGetProperty("/api/v2/status", out _));
        Assert.True(v1Path.GetProperty("get").GetProperty("deprecated").GetBoolean());

        using HttpResponseMessage v2DocResp = await client.GetAsync(new Uri("/openapi/v2.json", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, v2DocResp.StatusCode);
        using JsonDocument v2Doc = JsonDocument.Parse(await v2DocResp.Content.ReadAsStringAsync(ct));
        Assert.True(v2Doc.RootElement.GetProperty("paths").TryGetProperty("/api/v2/status", out JsonElement v2Path));
        Assert.False(v2Doc.RootElement.GetProperty("paths").TryGetProperty("/api/v1/status", out _));
        Assert.False(v2Path.GetProperty("get").TryGetProperty("deprecated", out _));

        // 4. openapi:export --all --output <dir> writes both documents deterministically.
        string exportDir = Path.Combine(Path.GetTempPath(), $"kern-openapi-all-{Guid.NewGuid():N}");
        try
        {
            TestConsole console = new();
            OpenApiExportCommand command = new();
            int exitCode = await command.ExecuteAsync(
                new KernCommandContext(app, ["--all", "--output", exportDir], console, [command], TimeProvider.System, options),
                ct);
            Assert.Equal(0, exitCode);
            Assert.True(File.Exists(Path.Combine(exportDir, "v1.json")));
            Assert.True(File.Exists(Path.Combine(exportDir, "v2.json")));
        }
        finally
        {
            if (Directory.Exists(exportDir))
            {
                Directory.Delete(exportDir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1")]
    [InlineData("V1")]
    [InlineData("v0")]
    [InlineData("v1/../../etc")]
    public void MapApiVersion_RejectsInvalidVersionTokens(string badVersion)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        WebApplication app = builder.Build();

        _ = Assert.Throws<ArgumentException>(() => app.MapApiVersion(badVersion));
    }

    [Fact]
    public void OpenApiValidator_RejectsDuplicateDocumentNamesPathsAndInvalidApiVersions()
    {
        KernOpenApiOptions options = new()
        {
            DocumentName = "v1",
            DocumentPath = "/openapi/v1.json",
            ApiVersion = "bad-ver",
        };
        options.AddDocument("v1", static dup => dup.DocumentPath = "/openapi/v1.json");

        IReadOnlyList<string> errors = KernOpenApiValidator.CollectErrors(options);
        Assert.Contains(errors, static e => e.Contains("OpenApi.ApiVersion", StringComparison.Ordinal));
        Assert.Contains(errors, static e => e.Contains("Duplicate OpenAPI document name", StringComparison.Ordinal));
        Assert.Contains(errors, static e => e.Contains("Duplicate OpenAPI document path", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OpenApiExportCommand_RejectsConflictingAllAndDocumentFlags()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = new() { EnableStaticAssets = false };
        await using WebApplication app = KernApp.Build([], options);
        OpenApiExportCommand command = new();

        TestConsole missingOutConsole = new();
        int missingOutExit = await command.ExecuteAsync(
            new KernCommandContext(app, ["--all"], missingOutConsole, [command], TimeProvider.System, options),
            ct);
        Assert.Equal(1, missingOutExit);
        Assert.Contains("--output", missingOutConsole.Output, StringComparison.Ordinal);

        TestConsole conflictConsole = new();
        int conflictExit = await command.ExecuteAsync(
            new KernCommandContext(app, ["--all", "--document", "v1", "--output", "out"], conflictConsole, [command], TimeProvider.System, options),
            ct);
        Assert.Equal(1, conflictExit);
        Assert.Contains("cannot be used together", conflictConsole.Output, StringComparison.Ordinal);
    }
}
