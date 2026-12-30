using System.Net;
using System.Security.Claims;
using Kern.Admin;
using Kern.Auth;
using Kern.Core;
using Kern.Jobs;
using Kern.Playground.Bootstrap;
using Kern.Verify;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;

namespace Kern.Tests;

public sealed class AdminPlaywrightUiTests
{
    private static readonly (string Name, int Width, int Height, bool HasTouch, bool IsMobile)[] _viewports =
    [
        ("phone", 360, 800, true, true),
        ("tablet", 768, 1024, true, false),
        ("desktop", 1280, 800, false, false),
    ];

    private static readonly (string Name, ColorScheme Scheme)[] _themes =
    [
        ("light", ColorScheme.Light),
        ("dark", ColorScheme.Dark),
    ];

    [Fact]
    public async Task AdminDashboardAndSsr_RenderWithoutOverflowOrErrorsAcrossViewportsAndThemes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = AppOptions.Create();
        options.EnableStaticAssets = false;
        ConfigurePlaygroundStaticFiles(options);
        options.ConfigureBuilder += static builder => builder.WebHost.UseUrls("http://127.0.0.1:0");
        options.ConfigureServices += static services => services.AddHttpClient();
        options.Routes.Web += static web =>
        {
            web.MapGet("/__test/mint-admin", async (HttpContext ctx, IKernSessionManager sessions) =>
            {
                ClaimsPrincipal principal = new(new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.NameIdentifier, "playwright-admin"),
                        new Claim(ClaimTypes.Name, "Playwright Admin"),
                        new Claim(ClaimTypes.Role, "Admin"),
                        new Claim("kern:tz", "Europe/Vienna"),
                    ],
                    KernAuthDefaults.AuthenticationScheme));
                await sessions.SignInAsync(ctx, principal, cancellationToken: ctx.RequestAborted);
                return Results.Ok();
            });
        };

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);

        string baseUrl = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();

        // Seed stressful data (long unbroken string, failed job, workflow, rate-limit window, verify summary).
        IQueueDriver queue = app.Services.GetRequiredService<IQueueDriver>();
        string longWord = new('X', 120);
        await queue.PushAsync(
            new QueueEnqueueItem("default", $"stress.{longWord}", "{\"secret\":\"never-render\"}", 3, TimeSpan.Zero, null),
            ct);
        IReadOnlyList<ReservedJob> reserved = await queue.ReserveBatchAsync("default", 1, TimeSpan.FromMinutes(5), "pw-worker", ct);
        await queue.FailAsync(
            reserved[0].Id,
            reserved[0].LeaseToken,
            "StressTestException",
            $"LongToken={longWord} Password=HIDDEN_PW",
            ct);

        IKernVerifyReportStore reportStore = app.Services.GetRequiredService<IKernVerifyReportStore>();
        reportStore.Record(new VerifyReport(
            1,
            true,
            app.Services.GetRequiredService<TimeProvider>().GetUtcNow(),
            "loopback",
            new VerifySummary(1, 1, 0, 0, 5.2),
            [new VerifyCheckReport("admin", "admin:stress", "Stress", VerifyCategory.Feature, VerifyStatus.Passed, 5.2, $"Ok {longWord}", [])]));

        string? screenshotDir = Environment.GetEnvironmentVariable("KERN_ADMIN_SCREENSHOT_DIR");
        if (!string.IsNullOrWhiteSpace(screenshotDir))
        {
            Directory.CreateDirectory(screenshotDir);
        }

        using HttpClient http = app.Services.GetRequiredService<IHttpClientFactory>().CreateClient();
        using HttpResponseMessage mintResp = await http.GetAsync(new Uri($"{baseUrl}/__test/mint-admin"), ct);
        Assert.Equal(HttpStatusCode.OK, mintResp.StatusCode);
        string adminCookie = mintResp.Headers.GetValues("Set-Cookie").First().Split(';', 2)[0];

        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await LaunchChromiumAsync(playwright);

        string[] paths = [KernAdminOptions.DefaultRoutePrefix, "/ssr"];
        foreach (string path in paths)
        {
            foreach ((string vpName, int width, int height, bool hasTouch, bool isMobile) in _viewports)
            {
                foreach ((string themeName, ColorScheme scheme) in _themes)
                {
                    await using IBrowserContext browserContext = await browser.NewContextAsync(new BrowserNewContextOptions
                    {
                        ViewportSize = new ViewportSize { Width = width, Height = height },
                        ColorScheme = scheme,
                        HasTouch = hasTouch,
                        IsMobile = isMobile,
                        ExtraHTTPHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["Cookie"] = adminCookie,
                        },
                    });

                    IPage page = await browserContext.NewPageAsync();
                    List<string> consoleErrors = [];
                    List<string> failedRequests = [];

                    page.Console += (_, msg) =>
                    {
                        if (string.Equals(msg.Type, "error", StringComparison.OrdinalIgnoreCase))
                        {
                            consoleErrors.Add(msg.Text);
                        }
                    };
                    page.PageError += (_, err) => consoleErrors.Add(err);
                    page.Response += (_, resp) =>
                    {
                        if (resp.Status >= 400)
                        {
                            failedRequests.Add($"{resp.Status} {resp.Url}");
                        }
                    };

                    IResponse? nav = await page.GotoAsync(
                        $"{baseUrl}{path}",
                        new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 15_000 });

                    Assert.NotNull(nav);
                    Assert.Equal(200, nav.Status);

                    bool hasOverflow = await page.EvaluateAsync<bool>(
                        "() => document.documentElement.scrollWidth > Math.min(window.innerWidth, document.documentElement.clientWidth) + 1");

                    Assert.False(hasOverflow, $"Horizontal overflow on {path} at {width}x{height} ({vpName}, {themeName}).");
                    Assert.True(
                        consoleErrors.Count == 0,
                        $"Console errors on {path} ({vpName}, {themeName}): {string.Join(" | ", consoleErrors)}; failed requests: {string.Join(" | ", failedRequests)}");
                    Assert.True(
                        failedRequests.Count == 0,
                        $"Failed requests on {path} ({vpName}, {themeName}): {string.Join(" | ", failedRequests)}");

                    if (path == KernAdminOptions.DefaultRoutePrefix)
                    {
                        bool hasTimeZone = await page.GetByText("Europe/Vienna").First.IsVisibleAsync();
                        Assert.True(hasTimeZone, "Admin dashboard did not render resolved claim time zone Europe/Vienna.");
                        Assert.DoesNotContain("HIDDEN_PW", await page.ContentAsync(), StringComparison.Ordinal);
                        Assert.DoesNotContain("never-render", await page.ContentAsync(), StringComparison.Ordinal);
                    }

                    if (!string.IsNullOrWhiteSpace(screenshotDir) && vpName is "phone" or "desktop")
                    {
                        string slug = path == "/ssr" ? "ssr" : "admin";
                        string filePath = Path.Combine(screenshotDir, $"{slug}-{vpName}-{themeName}.png");
                        await page.ScreenshotAsync(new PageScreenshotOptions { Path = filePath, FullPage = true });
                    }
                }
            }
        }

        await app.StopAsync(ct);
    }

    private static async Task<IBrowser> LaunchChromiumAsync(IPlaywright playwright)
    {
        try
        {
            return await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        }
        catch (PlaywrightException)
        {
            string browsersRoot = Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH") ?? "/opt/ms-playwright";
            string? fallbackExecutable = FindChromiumExecutable(browsersRoot);
            if (fallbackExecutable is null)
            {
                throw;
            }

            return await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Headless = true,
                ExecutablePath = fallbackExecutable,
            });
        }
    }

    private static string? FindChromiumExecutable(string root)
    {
        if (!Directory.Exists(root))
        {
            return null;
        }

        foreach (string dir in Directory.EnumerateDirectories(root, "chromium-*").OrderDescending(StringComparer.Ordinal))
        {
            string candidate = Path.Combine(dir, "chrome-linux64", "chrome");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            string legacyCandidate = Path.Combine(dir, "chrome-linux", "chrome");
            if (File.Exists(legacyCandidate))
            {
                return legacyCandidate;
            }
        }

        return null;
    }

    internal static void ConfigurePlaygroundStaticFiles(KernOptions options)
    {
        string playgroundRoot = FindPlaygroundDirectory();
        string playgroundWwwRoot = Path.Combine(playgroundRoot, "wwwroot");

        options.ConfigureBuilder += builder =>
        {
            builder.Environment.ContentRootPath = playgroundRoot;
            builder.Environment.WebRootPath = playgroundWwwRoot;
            builder.Environment.WebRootFileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(playgroundWwwRoot);
        };
        options.ConfigureMiddleware += static app => app.UseStaticFiles();
    }

    private static string FindPlaygroundDirectory()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "samples", "Kern.Playground");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate samples/Kern.Playground from test output directory.");
    }
}
