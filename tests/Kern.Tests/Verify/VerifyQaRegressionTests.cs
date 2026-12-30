using System.Text.Json;
using Kern.Auth;
using Kern.Cli;
using Kern.Cli.Commands;
using Kern.Core;
using Kern.Verify;
using Kern.Verify.Browser;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Spectre.Console.Testing;

namespace Kern.Tests.Verify;

public sealed class VerifyQaRegressionTests : IDisposable
{
    private readonly string _tempDir;

    public VerifyQaRegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"kern-verify-qa-reg-{Guid.NewGuid():N}");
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
    public async Task NumericCategoryIsRejectedWithExitCode2AndValidJsonError()
    {
        TestConsole console = new();
        KernOptions options = new()
        {
            AppName = "Numeric Category Test",
            Console = console,
            EnableRazorComponents = false,
            EnableStaticAssets = false,
        };
        options.Packages.Add(new KernVerifyPackage());

        int exitCode = await KernApp.RunAsync(
            ["verify", "--category", "999", "--json"],
            options,
            TestContext.Current.CancellationToken);

        Assert.Equal(2, exitCode);
        using JsonDocument doc = JsonDocument.Parse(console.Output);
        Assert.False(doc.RootElement.GetProperty("passed").GetBoolean());
        Assert.Contains("valid category", doc.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ThrowingVerifierDoesNotDuplicateEvidenceItems()
    {
        TestConsole console = new();
        KernOptions options = new()
        {
            AppName = "Evidence Dedup Test",
            Console = console,
            EnableRazorComponents = false,
            EnableStaticAssets = false,
        };
        options.Packages.Add(new KernVerifyPackage(static verify =>
        {
            verify.EnableFrameworkChecks = false;
            verify.AddCheck("boom", "boom:throws", "Adds evidence then throws", static (ctx, _) =>
            {
                ctx.Evidence.Add("marker", "once");
                throw new InvalidOperationException("kaboom");
            });
        }));

        int exitCode = await KernApp.RunAsync(["verify", "--json"], options, TestContext.Current.CancellationToken);

        Assert.Equal(1, exitCode);
        using JsonDocument doc = JsonDocument.Parse(console.Output);
        JsonElement evidence = doc.RootElement.GetProperty("checks")[0].GetProperty("evidence");
        int markerCount = evidence.EnumerateArray().Count(static item => item.GetProperty("key").GetString() == "marker");
        Assert.Equal(1, markerCount);
    }

    [Fact]
    public async Task AuthMatrixIsolatesThrowingRouteHandlerAndEvaluatesRemainingCells()
    {
        TestConsole console = new();
        KernOptions options = new()
        {
            AppName = "Auth Matrix 500 Isolation",
            Console = console,
            EnableRazorComponents = false,
            EnableStaticAssets = false,
        };
        options.Routes.Api = static api =>
        {
            api.MapGet("/crash", static () =>
            {
                throw new InvalidOperationException("Simulated 500 crash");
            }).RequireAuthorization();

            api.MapGet("/ok", static () => Results.Ok(new { ok = true }))
                .RequireAuthorization();
        };
        options.Packages.Add(new KernAuthPackage());
        options.Packages.Add(new KernVerifyPackage(static verify =>
        {
            verify.EnableFrameworkChecks = false;
            verify.ConfigureAuthMatrix(static matrix =>
            {
                matrix.AddPersona("member", static p =>
                {
                    p.UserId = "u1";
                    p.Roles.Add("Member");
                });
                matrix.RequireAuthenticated("GET", "/api/crash", expectedStatus: StatusCodes.Status200OK);
                matrix.RequireAuthenticated("GET", "/api/ok", expectedStatus: StatusCodes.Status200OK);
            });
        }));

        int exitCode = await KernApp.RunAsync(["verify", "--feature", "auth", "--json"], options, TestContext.Current.CancellationToken);

        Assert.Equal(1, exitCode);
        using JsonDocument doc = JsonDocument.Parse(console.Output);
        JsonElement cells = doc.RootElement.GetProperty("checks")[0].GetProperty("matrixCells");
        Assert.Equal(4, cells.GetArrayLength()); // 2 endpoints x 2 personas (anonymous + member)
        Assert.Contains(
            cells.EnumerateArray(),
            static c => c.GetProperty("pattern").GetString() == "/api/crash"
                && c.GetProperty("persona").GetString() == "member"
                && !c.GetProperty("passed").GetBoolean());
        Assert.Contains(
            cells.EnumerateArray(),
            static c => c.GetProperty("pattern").GetString() == "/api/ok"
                && c.GetProperty("persona").GetString() == "member"
                && c.GetProperty("passed").GetBoolean());
    }

    [Fact]
    public async Task InertiaSpecStepAllows409And403AssertionsAndReportsPartialBrowserSkipsAccurately()
    {
        string specPath = Path.Combine(_tempDir, "inertia-and-skip.verify.json");
        await File.WriteAllTextAsync(
            specPath,
            """
            {
              "feature": "hybrid",
              "name": "hybrid:inertia-409-and-partial-skip",
              "description": "Asserts 409 on protected Inertia route and partially skips browser step",
              "steps": [
                {
                  "type": "inertia",
                  "method": "GET",
                  "path": "/protected",
                  "persona": "anonymous",
                  "expectStatus": 409,
                  "expectHeaders": {
                    "X-Inertia-Location": "/login?expired=1"
                  }
                },
                {
                  "type": "browser",
                  "path": "/public"
                }
              ]
            }
            """,
            TestContext.Current.CancellationToken);

        TestConsole console = new();
        KernOptions options = new()
        {
            AppName = "Hybrid Partial Skip Test",
            Console = console,
            EnableRazorComponents = false,
            EnableStaticAssets = false,
        };
        options.Routes.Web = static web =>
        {
            web.MapGet("/protected", static () => Results.Ok("secret")).RequireAuthorization();
            web.MapGet("/public", static () => Results.Ok("public"));
        };
        options.Packages.Add(new KernAuthPackage());
        options.Packages.Add(new KernVerifyPackage(verify =>
        {
            verify.EnableFrameworkChecks = false;
            verify.BrowserVerifierFactory = static _ => new FakeBrowserVerifier();
            verify.AddSpecFile(specPath);
        }));

        int exitCode = await KernApp.RunAsync(["verify", "--no-browser", "--json"], options, TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        using JsonDocument doc = JsonDocument.Parse(console.Output);
        JsonElement check = doc.RootElement.GetProperty("checks")[0];
        Assert.Equal("Passed", check.GetProperty("status").GetString());
        Assert.Contains("1 of 2 declarative spec step(s) passed (1 skipped", check.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task KernVerifyCliEmitsJsonOnErrorsExtractsCompilerErrorAndParsesPackageJsonScriptsStrictly()
    {
        string csprojPath = Path.Combine(_tempDir, "App.csproj");
        await File.WriteAllTextAsync(csprojPath, "<Project Sdk=\"Microsoft.NET.Sdk.Web\"></Project>", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(_tempDir, "package.json"),
            """{"keywords":["check","types:check"],"scripts":{"build":"echo ok"}}""",
            TestContext.Current.CancellationToken);

        // 1. Conflicting --static-only --list emits valid JSON with exit 2
        TestConsole conflictConsole = new();
        int conflictExit = await KernCliApp.RunAsync(
            ["verify", "--project", csprojPath, "--static-only", "--list", "--json"],
            conflictConsole,
            TimeProvider.System,
            new StubProcessRunner(static (_, _, _) => new ProcessCommandResult(0, string.Empty, string.Empty)),
            TestContext.Current.CancellationToken);
        Assert.Equal(2, conflictExit);
        using (JsonDocument conflictDoc = JsonDocument.Parse(conflictConsole.Output))
        {
            Assert.False(conflictDoc.RootElement.GetProperty("passed").GetBoolean());
        }

        // 2. Failing dotnet:build stops early (skips format + app verify) and extracts actual CS error line
        List<string> invoked = [];
        TestConsole buildFailConsole = new();
        int buildFailExit = await KernCliApp.RunAsync(
            ["verify", "--project", csprojPath, "--json"],
            buildFailConsole,
            TimeProvider.System,
            new StubProcessRunner((file, args, _) =>
            {
                invoked.Add($"{file} {string.Join(' ', args)}");
                return new ProcessCommandResult(
                    1,
                    "Determining projects to restore...\nProgram.cs(3,9): error CS0029: Cannot implicitly convert type 'string' to 'int'",
                    string.Empty);
            }),
            TestContext.Current.CancellationToken);

        Assert.Equal(1, buildFailExit);
        Assert.Single(invoked); // Did NOT waste time running dotnet format or dotnet run!
        using (JsonDocument failDoc = JsonDocument.Parse(buildFailConsole.Output))
        {
            string msg = failDoc.RootElement.GetProperty("staticChecks")[0].GetProperty("message").GetString()!;
            Assert.Contains("error CS0029", msg, StringComparison.Ordinal);
        }

        // 3. package.json keywords ["check", "types:check"] do NOT trigger npm run when absent from "scripts"
        List<string> npmInvoked = [];
        TestConsole pkgConsole = new();
        int pkgExit = await KernCliApp.RunAsync(
            ["verify", "--project", csprojPath, "--static-only", "--json"],
            pkgConsole,
            TimeProvider.System,
            new StubProcessRunner((file, args, _) =>
            {
                if (file == "npm")
                {
                    npmInvoked.Add(string.Join(' ', args));
                }

                return new ProcessCommandResult(0, string.Empty, string.Empty);
            }),
            TestContext.Current.CancellationToken);

        Assert.Equal(0, pkgExit);
        Assert.Empty(npmInvoked);
    }

    private sealed class StubProcessRunner(Func<string, IReadOnlyList<string>, string, ProcessCommandResult> handler) : IProcessCommandRunner
    {
        public Task<ProcessCommandResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(handler(fileName, arguments, workingDirectory));
        }
    }
}
