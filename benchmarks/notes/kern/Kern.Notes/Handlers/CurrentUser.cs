using System.Globalization;
using System.Security.Claims;

namespace Kern.Notes.Handlers;

internal static class CurrentUser
{
    // Both Kern.Cookie sessions and Kern.ApiToken bearer principals carry the user id as NameIdentifier.
    public static long? GetId(ClaimsPrincipal principal)
    {
        string? raw = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        return long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out long id) ? id : null;
    }
}
