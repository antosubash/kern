using Microsoft.AspNetCore.Http;

namespace Kern.Core.UI;

/// <summary>
/// Per-request theme mode preference helpers enabling server-rendered
/// <c>&lt;html data-theme="..."&gt;</c> with zero flash of wrong theme and zero inline scripts.
/// </summary>
public static class KernThemePreference
{
    public const string CookieName = "kern_theme";
    public const string Light = "light";
    public const string Dark = "dark";
    public const string System = "system";

    private const string _httpContextItemKey = "kern.theme_mode";

    public static string Resolve(HttpContext? httpContext, string cookieName = CookieName)
    {
        if (httpContext is null)
        {
            return string.Empty;
        }

        if (httpContext.Items.TryGetValue(_httpContextItemKey, out object? item)
            && item is string stored
            && IsExplicitMode(stored))
        {
            return stored;
        }

        if (httpContext.Request.Cookies.TryGetValue(cookieName, out string? raw)
            && IsExplicitMode(raw))
        {
            httpContext.Response.Headers.Append("Vary", "Cookie");
            httpContext.Items[_httpContextItemKey] = raw;
            return raw;
        }

        return string.Empty;
    }

    public static void SetForRequest(HttpContext httpContext, string mode)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ValidateMode(mode);

        httpContext.Items[_httpContextItemKey] = string.Equals(mode, System, StringComparison.Ordinal)
            ? string.Empty
            : mode;
    }

    /// <summary>
    /// Writes or clears the theme preference cookie on <paramref name="response"/>.
    /// </summary>
    public static void AppendCookie(
        HttpResponse response,
        string mode,
        string cookieName = CookieName,
        bool secure = true)
    {
        ArgumentNullException.ThrowIfNull(response);
        ValidateMode(mode);

        if (string.Equals(mode, System, StringComparison.Ordinal))
        {
            response.Cookies.Delete(cookieName, new CookieOptions
            {
                Path = "/",
                Secure = secure,
                SameSite = SameSiteMode.Lax,
                HttpOnly = false,
            });
            return;
        }

        response.Cookies.Append(cookieName, mode, new CookieOptions
        {
            Path = "/",
            Secure = secure,
            SameSite = SameSiteMode.Lax,
            HttpOnly = false,
            MaxAge = TimeSpan.FromDays(400),
            IsEssential = true,
        });
    }

    public static bool IsExplicitMode(string? value) =>
        string.Equals(value, Light, StringComparison.Ordinal)
        || string.Equals(value, Dark, StringComparison.Ordinal);

    private static void ValidateMode(string mode)
    {
        if (!IsExplicitMode(mode) && !string.Equals(mode, System, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Unsupported theme mode '{mode}'. Use 'light', 'dark', or 'system'.",
                nameof(mode));
        }
    }
}
