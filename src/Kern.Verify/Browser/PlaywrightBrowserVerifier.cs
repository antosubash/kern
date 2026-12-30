using System.Globalization;
using Microsoft.Playwright;

namespace Kern.Verify.Browser;

/// <summary>
/// Headless Chromium <see cref="IBrowserVerifier"/> backed by <see cref="Microsoft.Playwright"/>.
/// Creates a fresh isolated <see cref="IBrowserContext"/> per check (Rule 9).
/// </summary>
public sealed class PlaywrightBrowserVerifier : IBrowserVerifier
{
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private string? _unavailableReason;

    public async Task<BrowserCheckResult> CheckPageAsync(
        Uri baseUrl,
        BrowserCheckRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        IBrowser? browser = await EnsureBrowserAsync(cancellationToken);
        if (browser is null)
        {
            return BrowserCheckResult.Unavailable(
                _unavailableReason ?? "Playwright Chromium browser is unavailable.");
        }

        (int width, int height, bool hasTouch) = ResolveViewport(request.Viewport);
        ColorScheme colorScheme = request.ColorScheme == BrowserColorScheme.Dark
            ? ColorScheme.Dark
            : ColorScheme.Light;

        BrowserNewContextOptions contextOptions = new()
        {
            ViewportSize = new ViewportSize { Width = width, Height = height },
            ColorScheme = colorScheme,
            HasTouch = hasTouch,
            IsMobile = request.Viewport == BrowserViewportPreset.Phone,
        };

        if (!string.IsNullOrWhiteSpace(request.CookieHeader))
        {
            contextOptions.ExtraHTTPHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Cookie"] = request.CookieHeader,
            };
        }

        await using IBrowserContext browserContext = await browser.NewContextAsync(contextOptions);
        IPage page = await browserContext.NewPageAsync();

        List<string> consoleErrors = [];
        List<string> failedRequests = [];

        page.Console += (_, msg) =>
        {
            if (string.Equals(msg.Type, "error", StringComparison.OrdinalIgnoreCase))
            {
                consoleErrors.Add(VerifySecretRedactor.RedactText(msg.Text));
            }
        };

        page.PageError += (_, errorText) =>
        {
            consoleErrors.Add(VerifySecretRedactor.RedactText(errorText));
        };

        page.Response += (_, response) =>
        {
            if (response.Status >= 400)
            {
                failedRequests.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} {1}",
                    response.Status,
                    VerifySecretRedactor.RedactText(response.Url)));
            }
        };

        Uri targetUri = new(baseUrl, request.Path);
        IResponse? navResponse = await page.GotoAsync(
            targetUri.ToString(),
            new PageGotoOptions
            {
                WaitUntil = WaitUntilState.NetworkIdle,
                Timeout = 15_000,
            });

        int? httpStatus = navResponse?.Status;
        List<string> failures = [];

        if (httpStatus is >= 400)
        {
            failures.Add($"Navigation to '{request.Path}' returned HTTP {httpStatus}.");
        }

        if (!string.IsNullOrWhiteSpace(request.ExpectText))
        {
            bool visible = await page.GetByText(request.ExpectText).First.IsVisibleAsync();
            if (!visible)
            {
                failures.Add($"Expected visible text '{request.ExpectText}' was not found on '{request.Path}'.");
            }
        }

        if (!string.IsNullOrWhiteSpace(request.ExpectSelector))
        {
            bool visible = await page.Locator(request.ExpectSelector).First.IsVisibleAsync();
            if (!visible)
            {
                failures.Add($"Expected visible selector '{request.ExpectSelector}' was not found on '{request.Path}'.");
            }
        }

        bool hasOverflow = false;
        if (request.ExpectNoHorizontalOverflow)
        {
            hasOverflow = await page.EvaluateAsync<bool>(
                "() => document.documentElement.scrollWidth > Math.min(window.innerWidth, document.documentElement.clientWidth) + 1");
            if (hasOverflow)
            {
                failures.Add($"Horizontal overflow detected at {width}x{height} ({request.Viewport}, {request.ColorScheme}).");
            }
        }

        if (request.ExpectNoConsoleErrors && consoleErrors.Count > 0)
        {
            failures.Add($"Console/page errors detected ({consoleErrors.Count}): {consoleErrors[0]}");
        }

        if (request.ExpectNoFailedRequests && failedRequests.Count > 0)
        {
            failures.Add($"Failed network requests ({failedRequests.Count}): {failedRequests[0]}");
        }

        string summary = failures.Count == 0
            ? $"Verified '{request.Path}' at {width}x{height} ({request.Viewport}, {request.ColorScheme})."
            : string.Join(" ", failures);

        return new BrowserCheckResult(
            failures.Count == 0,
            false,
            httpStatus,
            summary,
            consoleErrors,
            failedRequests,
            hasOverflow,
            failures);
    }

    public async ValueTask DisposeAsync()
    {
        if (_browser is not null)
        {
            await _browser.DisposeAsync();
            _browser = null;
        }

        _playwright?.Dispose();
        _playwright = null;
        _initLock.Dispose();
    }

    private async Task<IBrowser?> EnsureBrowserAsync(CancellationToken cancellationToken)
    {
        await _initLock.WaitAsync(cancellationToken);
        try
        {
            if (_browser is not null || _unavailableReason is not null)
            {
                return _browser;
            }

            _playwright = await Playwright.CreateAsync();
            _browser = await LaunchChromiumAsync(_playwright);
            return _browser;
        }
        catch (PlaywrightException ex)
        {
            _unavailableReason =
                $"Playwright Chromium is not available ({VerifySecretRedactor.RedactText(ex.Message)}). Install Chromium with 'playwright install chromium' or pass --no-browser.";
            return null;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private static async Task<IBrowser> LaunchChromiumAsync(IPlaywright playwright)
    {
        try
        {
            return await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        }
        catch (PlaywrightException)
        {
            string? browsersRoot = Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH");
            string? fallbackExecutable = !string.IsNullOrWhiteSpace(browsersRoot)
                ? FindChromiumExecutable(browsersRoot)
                : null;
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

    private static (int Width, int Height, bool HasTouch) ResolveViewport(BrowserViewportPreset preset) =>
        preset switch
        {
            BrowserViewportPreset.Phone => (360, 800, true),
            BrowserViewportPreset.Tablet => (768, 1024, true),
            _ => (1280, 800, false),
        };
}
