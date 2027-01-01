using Kern.Core;
using Kern.Core.Notifications;
using Kern.Playground.Bootstrap;
using Kern.Playground.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;

namespace Kern.Tests;

public sealed class NotificationPlaywrightUiTests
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
    public async Task NotificationBellAndSsrPage_RenderCleanlyAcrossViewportsAndThemes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = AppOptions.Create();
        options.EnableStaticAssets = false;
        PlaygroundStaticFilesHelper.ConfigurePlaygroundStaticFiles(options);
        options.ConfigureBuilder += static builder => builder.WebHost.UseUrls("http://127.0.0.1:0");

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);

        await using (AsyncServiceScope scope = app.Services.CreateAsyncScope())
        {
            INotificationStore store = scope.ServiceProvider.GetRequiredService<INotificationStore>();
            ITaskRepository repo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();
            await repo.AddAsync("Bell UI Task", "Verify notification bell layout", ct);
            await store.EnsureSchemaAsync(ct);

            string longToken = new('N', 120);
            _ = await store.CreateAsync(
                new NotificationRecord(
                    Guid.CreateVersion7(),
                    "demo-user",
                    "task.assigned",
                    $"Assigned_{longToken}",
                    "Please review this task across phone, tablet, and desktop layouts.",
                    "/tasks",
                    new Dictionary<string, string>(StringComparer.Ordinal),
                    readAt: null,
                    new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero)),
                ct);
        }

        string baseUrl = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();
        string password = Environment.GetEnvironmentVariable("PLAYGROUND_DEMO_PASSWORD") ?? "kern-demo-pass";

        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await LaunchChromiumAsync(playwright);

        foreach ((string vpName, int width, int height, bool hasTouch, bool isMobile) in _viewports)
        {
            foreach ((string themeName, ColorScheme scheme) in _themes)
            {
                await using IBrowserContext context = await browser.NewContextAsync(new BrowserNewContextOptions
                {
                    ViewportSize = new ViewportSize { Width = width, Height = height },
                    ColorScheme = scheme,
                    HasTouch = hasTouch,
                    IsMobile = isMobile,
                });

                IPage page = await context.NewPageAsync();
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

                IAPIResponse loginResp = await context.APIRequest.PostAsync(
                    $"{baseUrl}/api/auth/login",
                    new APIRequestContextOptions
                    {
                        DataObject = new { email = "demo@kern.dev", password },
                    });
                Assert.Equal(200, loginResp.Status);

                foreach (string path in new[] { "/ssr", "/tasks", "/notifications" })
                {
                    IResponse? nav = await page.GotoAsync(
                        $"{baseUrl}{path}",
                        new PageGotoOptions { WaitUntil = WaitUntilState.Load, Timeout = 15_000 });
                    Assert.NotNull(nav);
                    Assert.Equal(200, nav.Status);

                    ILocator bell = page.Locator("a[href='/notifications']");
                    await bell.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 10_000 });

                    bool hasOverflow = await page.EvaluateAsync<bool>(
                        "() => document.documentElement.scrollWidth > Math.min(window.innerWidth, document.documentElement.clientWidth) + 1");
                    Assert.False(hasOverflow, $"Horizontal overflow on {path} at {width}x{height} ({vpName}, {themeName}).");

                    Assert.True(
                        consoleErrors.Count == 0,
                        $"Console errors on {path} ({vpName}, {themeName}): {string.Join(" | ", consoleErrors)}");
                    Assert.True(
                        failedRequests.Count == 0,
                        $"Failed requests on {path} ({vpName}, {themeName}): {string.Join(" | ", failedRequests)}");

                    LocatorBoundingBoxResult? box = await bell.BoundingBoxAsync();
                    Assert.NotNull(box);
                    Assert.True(box.Width >= 24 && box.Height >= 24, $"Notification bell touch target too small on {path}.");
                }

                if (vpName == "desktop" && themeName == "light")
                {
                    ILocator unreadText = page.Locator("text=1 unread");
                    Assert.True(await unreadText.IsVisibleAsync(), "Expected '1 unread' indicator on /notifications.");
                    await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "mail: On" }).ClickAsync();
                    await page.WaitForLoadStateAsync(LoadState.Load);
                    Assert.True(await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "mail: Off" }).IsVisibleAsync());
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
}
