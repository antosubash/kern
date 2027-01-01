using System.Security.Claims;
using System.Text.Json;
using Kern.Auth;
using Kern.Core;
using Kern.Playground.Bootstrap;
using Kern.Verify;
using Kern.Verify.Specs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Spectre.Console.Testing;

namespace Kern.Tests.Verify;

public sealed class VerifySpecRunnerTests : IDisposable
{
    private readonly string _tempDir;

    public VerifySpecRunnerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"kern-verify-specs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void SpecLoaderRefusesUnknownJsonPropertiesMalformedJsonAndInvalidStepTypes()
    {
        string unknownPropFile = Path.Combine(_tempDir, "unknown.verify.json");
        File.WriteAllText(
            unknownPropFile,
            """
            {
              "feature": "tasks",
              "name": "tasks:unknown-prop",
              "description": "Has an unknown property",
              "bogusField": true,
              "steps": [{ "type": "http", "path": "/api/ping" }]
            }
            """);

        string badStepFile = Path.Combine(_tempDir, "bad-step.verify.json");
        File.WriteAllText(
            badStepFile,
            """
            {
              "feature": "tasks",
              "name": "tasks:bad-step",
              "description": "Has unsupported step type",
              "steps": [{ "type": "graphql", "path": "/graphql" }]
            }
            """);

        (IReadOnlyList<LoadedVerifySpec> specs, IReadOnlyList<string> errors) =
            VerifySpecLoader.LoadAll([_tempDir], []);

        Assert.Empty(specs);
        Assert.Contains(errors, static e => e.Contains("bogusField", StringComparison.Ordinal) || e.Contains("Invalid spec JSON", StringComparison.Ordinal));
        Assert.Contains(errors, static e => e.Contains("unsupported type 'graphql'", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SpecRunnerExecutesHttpPersonaJsonAndCliStepsAndReportsFailuresClearly()
    {
        string passSpecPath = Path.Combine(_tempDir, "pass.verify.json");
        await File.WriteAllTextAsync(
            passSpecPath,
            """
            {
              "feature": "orders",
              "name": "orders:spec-pass",
              "description": "Runs HTTP, persona auth, JSON path, and CLI checks",
              "steps": [
                {
                  "type": "http",
                  "method": "GET",
                  "path": "/api/orders/me",
                  "persona": "member",
                  "expectStatus": 200,
                  "expectJsonEquals": {
                    "user.id": "u-member",
                    "count": "2"
                  }
                },
                {
                  "type": "http",
                  "method": "GET",
                  "path": "/api/orders/me",
                  "persona": "anonymous",
                  "expectStatus": 401
                },
                {
                  "type": "cli",
                  "command": "route:list",
                  "expectExitCode": 0,
                  "expectOutputContains": "/api/orders/me"
                }
              ]
            }
            """,
            TestContext.Current.CancellationToken);

        string failSpecPath = Path.Combine(_tempDir, "fail.verify.json");
        await File.WriteAllTextAsync(
            failSpecPath,
            """
            {
              "feature": "orders",
              "name": "orders:spec-fail",
              "description": "Intentionally fails JSON expectation",
              "steps": [
                {
                  "type": "http",
                  "method": "GET",
                  "path": "/api/orders/me",
                  "persona": "member",
                  "expectStatus": 200,
                  "expectJsonEquals": {
                    "count": "999"
                  }
                }
              ]
            }
            """,
            TestContext.Current.CancellationToken);

        TestConsole console = new();
        KernOptions options = new()
        {
            AppName = "Spec Test App",
            Console = console,
            EnableRazorComponents = false,
            EnableStaticAssets = false,
        };
        options.Routes.Api = static api =>
        {
            api.MapGet("/orders/me", static (ClaimsPrincipal user) => Results.Ok(new
            {
                user = new { id = user.FindFirst(ClaimTypes.NameIdentifier)?.Value },
                count = 2,
            })).RequireAuthorization();
        };
        options.Packages.Add(new KernAuthPackage());
        options.Packages.Add(new KernVerifyPackage(verify =>
        {
            verify.EnableFrameworkChecks = false;
            verify.AddSpecDirectory(_tempDir);
            verify.AuthMatrix.AddPersona("member", static p =>
            {
                p.UserId = "u-member";
                p.Roles.Add("Member");
            });
            verify.AuthMatrix.Enabled = false;
        }));

        int exitCode = await KernApp.RunAsync(["verify", "--category", "Spec", "--json"], options, TestContext.Current.CancellationToken);

        Assert.Equal(1, exitCode);
        using JsonDocument doc = JsonDocument.Parse(console.Output);
        JsonElement checks = doc.RootElement.GetProperty("checks");

        Assert.Contains(
            checks.EnumerateArray(),
            static c => c.GetProperty("name").GetString() == "orders:spec-pass"
                && c.GetProperty("status").GetString() == "Passed");
        Assert.Contains(
            checks.EnumerateArray(),
            static c => c.GetProperty("name").GetString() == "orders:spec-fail"
                && c.GetProperty("status").GetString() == "Failed"
                && c.GetProperty("message").GetString()!.Contains("expected '999', got '2'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PlaygroundDeclarativeSpecsPassEndToEnd()
    {
        TestConsole console = new();
        KernOptions options = AppOptions.Create();
        options.Console = console;
        options.EnableStaticAssets = false;
        PlaygroundStaticFilesHelper.ConfigurePlaygroundStaticFiles(options);

        int exitCode = await KernApp.RunAsync(["verify", "--category", "Spec", "--json"], options, TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        using JsonDocument doc = JsonDocument.Parse(console.Output);
        Assert.True(doc.RootElement.GetProperty("passed").GetBoolean());
        JsonElement checks = doc.RootElement.GetProperty("checks");
        Assert.Contains(checks.EnumerateArray(), static c => c.GetProperty("name").GetString() == "tasks:declarative-spec");
        Assert.Contains(checks.EnumerateArray(), static c => c.GetProperty("name").GetString() == "auth:declarative-role-spec");
    }
}
