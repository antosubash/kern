using Kern.Core;
using Kern.Playground.Bootstrap;
using Kern.Playground.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;

namespace Kern.Tests;

public sealed class PaginationPlaywrightUiTests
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
    public async Task SsrAndInertiaPagination_RenderCleanlyAcrossViewportsAndThemes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = AppOptions.Create();
        options.EnableStaticAssets = false;
        PlaygroundStaticFilesHelper.ConfigurePlaygroundStaticFiles(options);
        options.ConfigureBuilder += static builder => builder.WebHost.UseUrls("http://127.0.0.1:0");

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);

        // Seed 15 tasks (including a long unbroken token) so multi-page pagination and ellipses render.
        await using (AsyncServiceScope scope = app.Services.CreateAsyncScope())
        {
            ITaskRepository repo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();
            string longWord = new('Z', 120);
            for (int i = 1; i <= 15; i++)
            {
                await repo.AddAsync(
                    i == 3 ? $"StressTask_{longWord}" : $"Paginated task {i}",
                    $"Seeded notes for pagination check {i}",
                    ct);
            }
        }

        string baseUrl = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();

        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await LaunchChromiumAsync(playwright);

        string[] paths =
        [
            "/ssr?mode=offset&page=1&perPage=2",
            "/ssr?mode=cursor&perPage=2",
            "/tasks?mode=offset&page=1&perPage=2",
            "/tasks?mode=cursor&perPage=2",
        ];

        foreach (string path in paths)
        {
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
                            string loc = msg.Location;
                            consoleErrors.Add(string.IsNullOrEmpty(loc) ? msg.Text : $"{msg.Text} ({loc})");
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
                    Assert.True(failedRequests.Count == 0, $"Failed requests on {path} ({vpName}, {themeName}): {string.Join(" | ", failedRequests)}");

                    ILocator pagerNav = page.Locator("nav[aria-label='Tasks pagination']");
                    Assert.True(await pagerNav.IsVisibleAsync(), $"Missing pagination nav on {path} ({vpName}, {themeName}).");

                    if (path.Contains("mode=offset", StringComparison.Ordinal))
                    {
                        ILocator current = pagerNav.Locator("[aria-current='page']");
                        Assert.True(await current.IsVisibleAsync(), $"Missing aria-current='page' on {path}.");
                    }

                    // Verify every interactive pagination control meets the >= 24x24px Rule 16/REVIEW touch-target minimum.
                    bool touchTargetsOk = await pagerNav.EvaluateAsync<bool>(
                        """
                        (nav) => {
                          const items = nav.querySelectorAll('a, button');
                          for (const el of items) {
                            const rect = el.getBoundingClientRect();
                            if (rect.width < 24 || rect.height < 24) {
                              return false;
                            }
                          }
                          return items.length > 0;
                        }
                        """);
                    Assert.True(touchTargetsOk, $"Touch target smaller than 24x24px on {path} ({vpName}, {themeName}).");
                }
            }
        }

        // End-to-end navigation check on desktop: SSR offset page 1 -> page 2 -> cursor next -> previous.
        await using (IBrowserContext navContext = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 1280, Height = 800 },
            ColorScheme = ColorScheme.Light,
        }))
        {
            IPage page = await navContext.NewPageAsync();
            await page.GotoAsync($"{baseUrl}/ssr?mode=offset&page=1&perPage=2", new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });
            ILocator nextLink = page.Locator("nav[aria-label='Tasks pagination'] a[rel='next']");
            await nextLink.FocusAsync();
            bool hasFocusOutline = await nextLink.EvaluateAsync<bool>(
                "el => parseFloat(getComputedStyle(el).outlineWidth) > 0");
            Assert.True(hasFocusOutline, "Pagination Next link should display a visible focus outline.");

            await nextLink.ClickAsync();
            await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
            Assert.Contains("page=2", page.Url, StringComparison.Ordinal);

            await page.GotoAsync($"{baseUrl}/ssr?mode=cursor&perPage=2", new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });
            await page.Locator("nav[aria-label='Tasks pagination'] a[rel='next']").ClickAsync();
            await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
            Assert.Contains("cursor=", page.Url, StringComparison.Ordinal);
            await page.Locator("nav[aria-label='Tasks pagination'] a[rel='prev']").ClickAsync();
            await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
            Assert.Equal(200, (await page.ReloadAsync())!.Status);

            await page.GotoAsync($"{baseUrl}/tasks?mode=offset&page=1&perPage=2", new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });
            ILocator tasksNext = page.Locator("nav[aria-label='Tasks pagination'] a[rel='next']");
            await tasksNext.ClickAsync();
            await page.WaitForURLAsync("**/tasks?*page=2*", new PageWaitForURLOptions { Timeout = 10_000 });
            await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Cursor", Exact = true }).ClickAsync();
            await page.WaitForURLAsync("**/tasks?*mode=cursor*", new PageWaitForURLOptions { Timeout = 10_000 });
            ILocator cursorNext = page.Locator("nav[aria-label='Tasks pagination'] a[rel='next']");
            await cursorNext.ClickAsync();
            await page.WaitForURLAsync("**/tasks?*cursor=*", new PageWaitForURLOptions { Timeout = 10_000 });
            await page.Locator("nav[aria-label='Tasks pagination'] a[rel='prev']").ClickAsync();
            await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
            Assert.True(await page.Locator("nav[aria-label='Tasks pagination']").IsVisibleAsync());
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
