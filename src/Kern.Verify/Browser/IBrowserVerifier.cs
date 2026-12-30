using System.Text.Json.Serialization;

namespace Kern.Verify.Browser;

[JsonConverter(typeof(JsonStringEnumConverter<BrowserViewportPreset>))]
public enum BrowserViewportPreset
{
    Phone,
    Tablet,
    Desktop,
}

[JsonConverter(typeof(JsonStringEnumConverter<BrowserColorScheme>))]
public enum BrowserColorScheme
{
    Light,
    Dark,
}

public sealed record BrowserCheckRequest
{
    public required string Path { get; init; }

    public BrowserViewportPreset Viewport { get; init; } = BrowserViewportPreset.Desktop;

    public BrowserColorScheme ColorScheme { get; init; } = BrowserColorScheme.Light;

    public string? ExpectText { get; init; }

    public string? ExpectSelector { get; init; }

    public bool ExpectNoConsoleErrors { get; init; } = true;

    public bool ExpectNoHorizontalOverflow { get; init; } = true;

    public bool ExpectNoFailedRequests { get; init; } = true;

    public string? CookieHeader { get; init; }
}

public sealed record BrowserCheckResult(
    bool Passed,
    bool BrowserUnavailable,
    int? HttpStatus,
    string Summary,
    IReadOnlyList<string> ConsoleErrors,
    IReadOnlyList<string> FailedRequests,
    bool HasHorizontalOverflow,
    IReadOnlyList<string> Failures)
{
    public static BrowserCheckResult Success(int? httpStatus, string summary) =>
        new(true, false, httpStatus, summary, [], [], false, []);

    public static BrowserCheckResult Unavailable(string message) =>
        new(false, true, null, message, [], [], false, [message]);
}

/// <summary>
/// Pluggable headless browser verification driver (real Playwright Chromium in production,
/// <see cref="FakeBrowserVerifier"/> in unit tests).
/// </summary>
public interface IBrowserVerifier : IAsyncDisposable
{
    Task<BrowserCheckResult> CheckPageAsync(
        Uri baseUrl,
        BrowserCheckRequest request,
        CancellationToken cancellationToken);
}
