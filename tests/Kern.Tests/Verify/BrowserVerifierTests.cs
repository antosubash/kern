using System.Net;
using System.Text.Json;
using Kern.Auth;
using Kern.Core;
using Kern.Verify;
using Kern.Verify.Browser;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Spectre.Console.Testing;

namespace Kern.Tests.Verify;

public sealed class BrowserVerifierTests : IDisposable
{
    private readonly string _tempDir;

    public BrowserVerifierTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"kern-verify-browser-{Guid.NewGuid():N}");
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
    public async Task DeclarativeBrowserSpecRunsAllViewportAndThemeCombinationsWithPersonaCookie()
    {
        string specPath = Path.Combine(_tempDir, "ui.verify.json");
        await File.WriteAllTextAsync(
            specPath,
            """
            {
              "feature": "dashboard",
              "name": "dashboard:responsive-ui",
              "description": "Verifies dashboard across phone and desktop in light and dark mode",
              "steps": [
                {
                  "type": "browser",
                  "path": "/dashboard",
                  "persona": "member",
                  "viewports": ["Phone", "Desktop"],
                  "colorSchemes": ["Light", "Dark"],
                  "expectText": "Welcome",
                  "expectNoConsoleErrors": true,
                  "expectNoHorizontalOverflow": true
                }
              ]
            }
            """,
            TestContext.Current.CancellationToken);

        FakeBrowserVerifier fakeBrowser = new();
        TestConsole console = new();
        KernOptions options = CreateBrowserTestApp(console, verify =>
        {
            verify.EnableFrameworkChecks = false;
            verify.BrowserVerifierFactory = _ => fakeBrowser;
            verify.AddSpecFile(specPath);
            verify.AuthMatrix.AddPersona("member", static p =>
            {
                p.UserId = "u-member";
                p.Roles.Add("Member");
            });
            verify.AuthMatrix.Enabled = false;
        });

        int exitCode = await KernApp.RunAsync(["verify", "--json"], options, TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.Equal(4, fakeBrowser.RecordedRequests.Count);
        Assert.All(fakeBrowser.RecordedRequests, static entry =>
        {
            Assert.Equal("127.0.0.1", entry.BaseUrl.Host);
            Assert.Equal("/dashboard", entry.Request.Path);
            Assert.False(string.IsNullOrWhiteSpace(entry.Request.CookieHeader));
        });
    }

    [Fact]
    public async Task NoBrowserFlagSkipsBrowserVerifiersAndBrowserSpecs()
    {
        string specPath = Path.Combine(_tempDir, "ui-skip.verify.json");
        await File.WriteAllTextAsync(
            specPath,
            """
            {
              "feature": "ui",
              "name": "ui:browser-spec",
              "description": "Skipped when --no-browser is set",
              "steps": [
                {
                  "type": "browser",
                  "path": "/dashboard"
                }
              ]
            }
            """,
            TestContext.Current.CancellationToken);

        FakeBrowserVerifier fakeBrowser = new();
        TestConsole console = new();
        KernOptions options = CreateBrowserTestApp(console, verify =>
        {
            verify.EnableFrameworkChecks = false;
            verify.BrowserVerifierFactory = _ => fakeBrowser;
            verify.AddSpecFile(specPath);
            verify.AddCheck(
                "ui",
                "ui:browser-csharp",
                "Browser category verifier",
                static async (ctx, ct) =>
                {
                    BrowserCheckResult res = await ctx.CheckBrowserPageAsync(
                        new BrowserCheckRequest { Path = "/dashboard" },
                        ct);
                    return res.Passed ? VerifyOutcome.Pass(res.Summary) : VerifyOutcome.Fail(res.Summary);
                },
                VerifyCategory.Browser);
        });

        int exitCode = await KernApp.RunAsync(["verify", "--no-browser", "--json"], options, TestContext.Current.CancellationToken);

        Assert.Equal(0, exitCode);
        Assert.Empty(fakeBrowser.RecordedRequests);

        using JsonDocument doc = JsonDocument.Parse(console.Output);
        Assert.Equal(2, doc.RootElement.GetProperty("summary").GetProperty("skipped").GetInt32());
    }

    [Fact]
    public async Task UnavailableBrowserSkipsByDefaultAndFailsWithRequireBrowser()
    {
        string specPath = Path.Combine(_tempDir, "ui-unavail.verify.json");
        await File.WriteAllTextAsync(
            specPath,
            """
            {
              "feature": "ui",
              "name": "ui:unavail",
              "description": "Tests unavailable browser handling",
              "steps": [
                {
                  "type": "browser",
                  "path": "/dashboard"
                }
              ]
            }
            """,
            TestContext.Current.CancellationToken);

        static FakeBrowserVerifier CreateUnavailable() =>
            new(static (_, _) => BrowserCheckResult.Unavailable("Chromium not installed."));

        TestConsole consoleSkip = new();
        KernOptions optionsSkip = CreateBrowserTestApp(consoleSkip, verify =>
        {
            verify.EnableFrameworkChecks = false;
            verify.BrowserVerifierFactory = _ => CreateUnavailable();
            verify.AddSpecFile(specPath);
        });

        int skipExit = await KernApp.RunAsync(["verify", "--json"], optionsSkip, TestContext.Current.CancellationToken);
        Assert.Equal(0, skipExit);
        using (JsonDocument skipDoc = JsonDocument.Parse(consoleSkip.Output))
        {
            Assert.Equal(1, skipDoc.RootElement.GetProperty("summary").GetProperty("skipped").GetInt32());
        }

        TestConsole consoleRequire = new();
        KernOptions optionsRequire = CreateBrowserTestApp(consoleRequire, verify =>
        {
            verify.EnableFrameworkChecks = false;
            verify.BrowserVerifierFactory = _ => CreateUnavailable();
            verify.AddSpecFile(specPath);
        });

        int failExit = await KernApp.RunAsync(["verify", "--require-browser", "--json"], optionsRequire, TestContext.Current.CancellationToken);
        Assert.Equal(1, failExit);
        using JsonDocument failDoc = JsonDocument.Parse(consoleRequire.Output);
        Assert.Equal(1, failDoc.RootElement.GetProperty("summary").GetProperty("failed").GetInt32());
    }

    [Fact]
    public async Task EphemeralLoopbackHostBindsToDynamicPortAndServesRequests()
    {
        KernOptions options = new()
        {
            AppName = "Loopback Host Test",
            HealthPath = "/up",
            EnableRazorComponents = false,
            EnableStaticAssets = false,
        };

        await using EphemeralLoopbackHost host = await EphemeralLoopbackHost.StartAsync(
            options,
            TestContext.Current.CancellationToken);

        Assert.Equal("127.0.0.1", host.BaseUrl.Host);
        Assert.True(host.BaseUrl.Port > 0);

        using SocketsHttpHandler handler = new();
        using HttpMessageInvoker invoker = new(handler);
        using HttpRequestMessage req = new(HttpMethod.Get, new Uri(host.BaseUrl, "/up"));
        using HttpResponseMessage resp = await invoker.SendAsync(req, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    private static KernOptions CreateBrowserTestApp(TestConsole console, Action<KernVerifyOptions> configureVerify)
    {
        KernOptions options = new()
        {
            AppName = "Browser Verify Test App",
            Console = console,
            EnableRazorComponents = false,
            EnableStaticAssets = false,
        };
        options.Routes.Web = static web =>
        {
            web.MapGet("/dashboard", static () => Results.Content("<html><body><h1>Welcome</h1></body></html>", "text/html"));
        };
        options.Packages.Add(new KernAuthPackage());
        options.Packages.Add(new KernVerifyPackage(configureVerify));
        return options;
    }
}
