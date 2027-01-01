using Microsoft.AspNetCore.Http;

namespace Kern.Core.UI;

/// <summary>
/// Shared Rule 16 UI conventions reused by Kern packages and applications so themes,
/// breakpoints, touch targets, time zones, expired logins, and conflict responses stay consistent.
/// </summary>
public static class KernUiConventions
{
    public const string AssetNamespace = "kern-ui";
    public const string StylesheetPath = "/vendor/kern-ui/kern-ui.css";
    public const string FrameStylesheetPath = "/vendor/kern-ui/kern-frame.css";
    public const string PartsStylesheetPath = "/vendor/kern-ui/kern-parts.css";
    public const string ThemeStylesheetPath = KernThemeStylesheet.AssetPath;
    public const string KolamPath = KernKolam.AssetPath;

    public const int PhoneBreakpointPx = 360;
    public const int TabletBreakpointPx = 640;
    public const int DesktopBreakpointPx = 1024;

    public const int MinTouchTargetPx = 44;
    public const int RecommendedTouchTargetPx = 48;

    public const string ThemeCookieName = KernThemePreference.CookieName;
    public const string TimeZoneClaimType = "kern:tz";
    public const string TimeZoneCookieName = "kern.tz";
    public const string TimeZoneHeaderName = "X-Kern-Timezone";
    public const string DefaultTimeZoneId = "UTC";
    public const int MaxTimeZoneIdLength = 64;

    public const string ExpiredLoginQueryParam = "expired";
    public const string ExpiredLoginQueryValue = "1";
    public const string InertiaLocationHeader = "X-Inertia-Location";

    public const int ConflictStatusCode = StatusCodes.Status409Conflict;
    public const string ConflictErrorType = "https://kern.dev/problems/conflict";
    public const string ConflictErrorCode = "conflict";
}

/// <summary>
/// Shared CSS custom property token names defined in <c>/vendor/kern-ui/kern-ui.css</c>.
/// </summary>
public static class KernUiTokens
{
    public const string Background = "--kern-bg";
    public const string Surface = "--kern-surface";
    public const string SurfaceSubtle = "--kern-surface-subtle";
    public const string Text = "--kern-text";
    public const string TextMuted = "--kern-text-muted";
    public const string Border = "--kern-border";
    public const string Accent = "--kern-accent";
    public const string AccentHover = "--kern-accent-hover";
    public const string AccentContrast = "--kern-accent-contrast";
    public const string Focus = "--kern-focus";
    public const string SuccessBackground = "--kern-success-bg";
    public const string SuccessText = "--kern-success-text";
    public const string WarningBackground = "--kern-warning-bg";
    public const string WarningText = "--kern-warning-text";
    public const string DangerBackground = "--kern-danger-bg";
    public const string DangerText = "--kern-danger-text";
    public const string InfoBackground = "--kern-info-bg";
    public const string InfoText = "--kern-info-text";
}
