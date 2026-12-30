using Microsoft.AspNetCore.Authentication;

namespace Kern.Auth;

#pragma warning disable CA1054, CA1055 // Local relative URL strings are intentionally validated before constructing redirects.
public static class KernRedirectValidator
{
    public static bool IsSafeLocalUrl(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return false;
        }

        if (url[0] != '/')
        {
            return false;
        }

        // Reject protocol-relative ("//evil.com") and backslash-normalized ("/\evil.com") redirects.
        if (url.Length > 1 && (url[1] == '/' || url[1] == '\\'))
        {
            return false;
        }

        for (int i = 0; i < url.Length; i++)
        {
            if (char.IsControl(url[i]))
            {
                return false;
            }
        }

        return true;
    }

    public static string SanitizeReturnUrl(string? url, string fallback = "/")
    {
        return IsSafeLocalUrl(url) ? url! : fallback;
    }

    public static AuthenticationProperties CreateChallengeProperties(string? returnUrl, string fallback = "/")
    {
        return new AuthenticationProperties
        {
            RedirectUri = SanitizeReturnUrl(returnUrl, fallback),
        };
    }
}
#pragma warning restore CA1054, CA1055
