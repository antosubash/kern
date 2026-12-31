using System.Net;
using System.Text.Json;
using Kern.Core;
using Kern.Core.OpenApi;
using Kern.Verify;
using Kern.Verify.Verifiers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class OpenApiExportAndVerifyTests
{
    [Fact]
    public async Task ExportCommand_WritesDeterministicJsonToStdoutAndFile()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string tempDir = Path.Combine(Path.GetTempPath(), $"kern-openapi-test-{Guid.NewGuid():N}");
        string outputPath = Path.Combine(tempDir, "nested", "openapi.v1.json");

        try
        {
            TestConsole firstConsole = new();
            int firstExit = await KernApp.RunAsync(["openapi:export"], CreateCliOptions(firstConsole), cancellationToken);
            Assert.Equal(0, firstExit);
            string firstJson = firstConsole.Output;

            TestConsole secondConsole = new();
            int secondExit = await KernApp.RunAsync(["openapi:export"], CreateCliOptions(secondConsole), cancellationToken);
            Assert.Equal(0, secondExit);
            Assert.Equal(firstJson, secondConsole.Output);

            using JsonDocument parsed = JsonDocument.Parse(firstJson);
            Assert.StartsWith("3.1.", parsed.RootElement.GetProperty("openapi").GetString(), StringComparison.Ordinal);
            Assert.True(parsed.RootElement.GetProperty("paths").TryGetProperty("/api/alpha", out _));
            Assert.True(parsed.RootElement.GetProperty("paths").TryGetProperty("/api/zeta", out _));

            TestConsole fileConsole = new();
            int fileExit = await KernApp.RunAsync(
                ["openapi:export", "--output", outputPath, "--document", "v1"],
                CreateCliOptions(fileConsole),
                cancellationToken);
            Assert.Equal(0, fileExit);
            Assert.True(File.Exists(outputPath));
            Assert.Equal(firstJson, await File.ReadAllTextAsync(outputPath, cancellationToken));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("--unknown")]
    [InlineData("positional")]
    [InlineData("--output")]
    [InlineData("--document")]
    [InlineData("--output=")]
    [InlineData("--document=")]
    [InlineData("--output", "--document", "v1")]
    [InlineData("--document", "missing-doc")]
    [InlineData("--output", "a.json", "--output", "b.json")]
    public async Task ExportCommand_RejectsInvalidFlagsAndUnknownDocument(params string[] extraArgs)
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        TestConsole console = new();
        string[] args = ["openapi:export", .. extraArgs];

        int exitCode = await KernApp.RunAsync(args, CreateCliOptions(console), cancellationToken);
        Assert.Equal(1, exitCode);
    }

    [Fact]
    public async Task OpenApiResponseVerifier_SkipsWhenNotRegistered_AndPassesOrFailsWhenRegistered()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;

        // 1. Not registered -> Skip
        KernOptions noOpenApiOptions = new()
        {
            EnableStaticAssets = false,
            EnableRazorComponents = false,
            ConfigureBuilder = static b => b.WebHost.UseTestServer(),
        };
        noOpenApiOptions.Packages.Add(new KernVerifyPackage());
        noOpenApiOptions.Routes.Api = static api => api.MapGet("/ping", static () => "pong");

        await using (WebApplication app = KernApp.Build([], noOpenApiOptions))
        {
            await app.StartAsync(cancellationToken);
            KernVerifyRunner runner = app.Services.GetRequiredService<KernVerifyRunner>();
            VerifyReport report = await runner.RunAsync(
                noOpenApiOptions,
                new VerifyRunOptions { SkipBrowser = true },
                hostServices: app.Services,
                transportOverride: null,
                hostApp: app,
                cancellationToken);
            VerifyCheckReport check = report.Checks.Single(static c => c.Name == "framework:openapi-responses");
            Assert.Equal(VerifyStatus.Skipped, check.Status);
            await app.StopAsync(cancellationToken);
        }

        // 2. Registered with documented + opted-out routes -> Pass
        KernOptions goodOptions = new()
        {
            EnableStaticAssets = false,
            EnableRazorComponents = false,
            ConfigureBuilder = static b => b.WebHost.UseTestServer(),
        };
        goodOptions.Packages.Add(new KernOpenApiPackage());
        goodOptions.Packages.Add(new KernVerifyPackage());
        goodOptions.Routes.Api = static api =>
        {
            api.MapGet("/ok", static () => TypedResults.Ok("ok")).WithName("api.ok");
            api.MapGet("/raw", static () => Results.Text("raw"))
                .ExcludeFromDescription()
                .ExcludeFromOpenApiResponseVerification("Raw stream endpoint");
        };

        await using (WebApplication app = KernApp.Build([], goodOptions))
        {
            await app.StartAsync(cancellationToken);
            KernVerifyRunner runner = app.Services.GetRequiredService<KernVerifyRunner>();
            VerifyReport report = await runner.RunAsync(
                goodOptions,
                new VerifyRunOptions { SkipBrowser = true },
                hostServices: app.Services,
                transportOverride: null,
                hostApp: app,
                cancellationToken);
            VerifyCheckReport check = report.Checks.Single(static c => c.Name == "framework:openapi-responses");
            Assert.Equal(VerifyStatus.Passed, check.Status);
            await app.StopAsync(cancellationToken);
        }

        // 3. Registered with undocumented route excluded from description (no opt-out) -> Fail
        KernOptions missingOptions = new()
        {
            EnableStaticAssets = false,
            EnableRazorComponents = false,
            ConfigureBuilder = static b => b.WebHost.UseTestServer(),
        };
        missingOptions.Packages.Add(new KernOpenApiPackage(static o =>
            o.ConfigureOpenApi = static openApi =>
            {
                openApi.ShouldInclude = static desc =>
                    !(desc.RelativePath?.Contains("hidden", StringComparison.OrdinalIgnoreCase) ?? false);
            }));
        missingOptions.Packages.Add(new KernVerifyPackage());
        missingOptions.Routes.Api = static api =>
        {
            api.MapGet("/ok", static () => TypedResults.Ok("ok")).WithName("api.ok");
            api.MapGet("/hidden", static () => TypedResults.Ok("hidden")).WithName("api.hidden");
        };

        await using (WebApplication app = KernApp.Build([], missingOptions))
        {
            await app.StartAsync(cancellationToken);
            KernVerifyRunner runner = app.Services.GetRequiredService<KernVerifyRunner>();
            VerifyReport report = await runner.RunAsync(
                missingOptions,
                new VerifyRunOptions { SkipBrowser = true },
                hostServices: app.Services,
                transportOverride: null,
                hostApp: app,
                cancellationToken);
            VerifyCheckReport check = report.Checks.Single(static c => c.Name == "framework:openapi-responses");
            Assert.Equal(VerifyStatus.Failed, check.Status);
            Assert.Contains("/api/hidden", check.Message, StringComparison.Ordinal);
            await app.StopAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task Playground_OpenApiSnapshot_MatchesExpectedDocumentAndPassesVerifier()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        KernOptions options = Kern.Playground.Bootstrap.AppOptions.Create();
        options.EnableStaticAssets = false;
        options.ConfigureBuilder = static b =>
        {
            b.Environment.EnvironmentName = Environments.Development;
            b.Environment.ApplicationName = "Kern.Playground";
            b.WebHost.UseTestServer();
        };

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(cancellationToken);

        using HttpClient client = app.GetTestClient();
        using HttpResponseMessage response = await client.GetAsync(
            new Uri(KernOpenApiOptions.DefaultDocumentPath, UriKind.Relative),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        string actualJson = await response.Content.ReadAsStringAsync(cancellationToken);
        string snapshotPath = Path.Combine(AppContext.BaseDirectory, "Snapshots", "playground.openapi.v1.json");
        string expectedJson = await File.ReadAllTextAsync(snapshotPath, cancellationToken);

        // Microsoft.AspNetCore.OpenApi defaults untagged route tags to the host's entry assembly name
        // (Kern.Tests here vs Kern.Playground when exported via `dotnet run --project samples/Kern.Playground -- openapi:export`).
        string normalizedActual = actualJson
            .ReplaceLineEndings("\n")
            .Replace("\"Kern.Tests\"", "\"Kern.Playground\"", StringComparison.Ordinal);
        Assert.Equal(expectedJson.ReplaceLineEndings("\n"), normalizedActual);

        KernVerifyRunner runner = app.Services.GetRequiredService<KernVerifyRunner>();
        VerifyReport report = await runner.RunAsync(
            options,
            new VerifyRunOptions { SkipBrowser = true },
            hostServices: app.Services,
            transportOverride: null,
            hostApp: app,
            cancellationToken);
        VerifyCheckReport check = report.Checks.Single(static c => c.Name == "framework:openapi-responses");
        Assert.Equal(VerifyStatus.Passed, check.Status);

        await app.StopAsync(cancellationToken);
    }

    private static KernOptions CreateCliOptions(TestConsole console)
    {
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            EnableRazorComponents = false,
            Console = console,
            ConfigureBuilder = static b => b.Environment.EnvironmentName = Environments.Production,
        };
        options.Packages.Add(new KernOpenApiPackage(static openApi => openApi.Title = "CLI Export Test API"));
        options.Routes.Api = static api =>
        {
            api.MapGet("/zeta", static () => TypedResults.Ok("z")).WithName("api.zeta");
            api.MapGet("/alpha", static () => TypedResults.Ok("a")).WithName("api.alpha");
        };
        return options;
    }
}
