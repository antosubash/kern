namespace Kern.Auth;

public static class KernAuthDefaults
{
    public const string AuthenticationScheme = "Kern.Cookie";
    public const string SessionIdClaimType = "kern:sid";
    public const string DefaultCookieName = "__kern_session";
    public const string DefaultLoginPath = "/login";
    public const string DefaultApiPrefix = "/api";
    public const string InertiaHeader = "X-Inertia";
    public const string InertiaLocationHeader = "X-Inertia-Location";
}
