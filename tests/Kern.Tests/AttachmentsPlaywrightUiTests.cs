using System.Text;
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

public sealed class AttachmentsPlaywrightUiTests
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
    public async Task SsrAndInertiaAttachments_RenderCleanlyAndUploadAcrossViewportsAndThemes()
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
            ITaskRepository repo = scope.ServiceProvider.GetRequiredService<ITaskRepository>();
            await repo.AddAsync("Upload verification task", "Task used by Playwright attachment UI checks", ct);
        }

        string baseUrl = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();

        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await LaunchChromiumAsync(playwright);

        string[] paths = ["/attachments", "/ssr/attachments"];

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
                        $"Console errors on {path} ({vpName}, {themeName}): {string.Join(" | ", consoleErrors)}");
                    Assert.True(
                        failedRequests.Count == 0,
                        $"Failed requests on {path} ({vpName}, {themeName}): {string.Join(" | ", failedRequests)}");
                }
            }
        }

        // End-to-end SSR upload (zero JS) and Inertia upload (proxied + direct presign/confirm) checks.
        await using IBrowserContext flowContext = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 1280, Height = 800 },
            ColorScheme = ColorScheme.Light,
        });
        IPage flowPage = await flowContext.NewPageAsync();

        await flowPage.GotoAsync($"{baseUrl}/ssr/attachments", new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });
        await flowPage.Locator("#ssr-file").SetInputFilesAsync(new FilePayload
        {
            Name = "ssr-note.txt",
            MimeType = "text/plain",
            Buffer = Encoding.UTF8.GetBytes("hello from zero-js ssr"),
        });
        await flowPage.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Upload file" }).ClickAsync();
        await flowPage.WaitForLoadStateAsync(LoadState.NetworkIdle);
        Assert.Contains("ssr-note.txt", await flowPage.ContentAsync(), StringComparison.Ordinal);

        await flowPage.GotoAsync($"{baseUrl}/attachments", new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });
        await flowPage.Locator("#direct-file").SetInputFilesAsync(new FilePayload
        {
            Name = "direct-note.txt",
            MimeType = "text/plain",
            Buffer = Encoding.UTF8.GetBytes("hello from direct presign upload"),
        });
        await flowPage.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Presign & upload" }).ClickAsync();
        await flowPage.GetByText("Direct presigned upload completed and verified.").WaitForAsync(new LocatorWaitForOptions { Timeout = 10_000 });
        Assert.Contains("direct-note.txt", await flowPage.ContentAsync(), StringComparison.Ordinal);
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
