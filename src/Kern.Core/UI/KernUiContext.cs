using System.Globalization;
using System.Security.Claims;
using Kern.Core.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Kern.Core.UI;

/// <summary>
/// Immutable per-request UI localization, time zone, and CSP nonce context (Rule 9 &amp; Rule 16).
/// </summary>
public sealed class KernUiContext
{
    public KernUiContext(
        CultureInfo culture,
        TimeZoneInfo timeZone,
        string? cspNonce = null,
        string? themeMode = null)
    {
        ArgumentNullException.ThrowIfNull(culture);
        ArgumentNullException.ThrowIfNull(timeZone);

        Culture = culture;
        TimeZone = timeZone;
        CspNonce = string.IsNullOrWhiteSpace(cspNonce) ? null : cspNonce;
        ThemeMode = KernThemePreference.IsExplicitMode(themeMode) ? themeMode! : string.Empty;
    }

    public static KernUiContext Default => new(CultureInfo.CurrentUICulture, TimeZoneInfo.Utc);

    public CultureInfo Culture { get; }

    public TimeZoneInfo TimeZone { get; }

    public string? CspNonce { get; }

    public string ThemeMode { get; }

    public string HtmlDir => Culture.TextInfo.IsRightToLeft ? "rtl" : "ltr";

    public string TimeZoneLabel => TimeZone.Id;

    public string HtmlLang =>
        string.IsNullOrWhiteSpace(Culture.Name)
        || string.Equals(Culture.TwoLetterISOLanguageName, "iv", StringComparison.OrdinalIgnoreCase)
            ? "en"
            : Culture.TwoLetterISOLanguageName;

    public string FormatTimestamp(DateTimeOffset timestamp, string format = "yyyy-MM-dd HH:mm")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(format);

        DateTimeOffset converted = TimeZoneInfo.ConvertTime(timestamp, TimeZone);
        return converted.ToString(format, Culture);
    }

    public string FormatTimestampWithZone(DateTimeOffset timestamp, string format = "yyyy-MM-dd HH:mm")
    {
        string formatted = FormatTimestamp(timestamp, format);
        return string.Concat(formatted, " ", TimeZoneLabel);
    }

    public static KernUiContext FromHttpContext(HttpContext? httpContext)
    {
        CultureInfo culture = CultureInfo.CurrentUICulture;
        if (httpContext is null)
        {
            return new KernUiContext(culture, TimeZoneInfo.Utc);
        }

        TimeZoneInfo timeZone = ResolveTimeZone(
            httpContext.User,
            httpContext.Request.Cookies,
            httpContext.Request.Headers);

        string themeMode = KernThemePreference.Resolve(httpContext);
        return new KernUiContext(culture, timeZone, KernCspNonce.Get(httpContext), themeMode);
    }

    public static TimeZoneInfo ResolveTimeZone(
        ClaimsPrincipal? user,
        IRequestCookieCollection? cookies,
        IHeaderDictionary? headers)
    {
        string? claimValue = user?.FindFirstValue(KernUiConventions.TimeZoneClaimType);
        if (TryResolveTimeZoneId(claimValue, out TimeZoneInfo? claimZone))
        {
            return claimZone;
        }

        if (cookies is not null
            && cookies.TryGetValue(KernUiConventions.TimeZoneCookieName, out string? cookieValue)
            && TryResolveTimeZoneId(cookieValue, out TimeZoneInfo? cookieZone))
        {
            return cookieZone;
        }

        if (headers is not null
            && headers.TryGetValue(KernUiConventions.TimeZoneHeaderName, out StringValues headerValues)
            && headerValues.Count == 1
            && TryResolveTimeZoneId(headerValues[0], out TimeZoneInfo? headerZone))
        {
            return headerZone;
        }

        return TimeZoneInfo.Utc;
    }

    private static bool TryResolveTimeZoneId(string? rawId, out TimeZoneInfo timeZone)
    {
        timeZone = TimeZoneInfo.Utc;
        if (string.IsNullOrWhiteSpace(rawId))
        {
            return false;
        }

        string candidate = rawId.Trim();
        if (candidate.Length == 0 || candidate.Length > KernUiConventions.MaxTimeZoneIdLength)
        {
            return false;
        }

        if (candidate.Any(static ch => char.IsControl(ch) || char.IsWhiteSpace(ch)))
        {
            return false;
        }

        if (TimeZoneInfo.TryFindSystemTimeZoneById(candidate, out TimeZoneInfo? resolved) && resolved is not null)
        {
            timeZone = resolved;
            return true;
        }

        return false;
    }
}
