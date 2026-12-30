namespace Kern.Auth;

public static class KernAuthDefaults
{
    public const string AuthenticationScheme = "Kern.Cookie";
    public const string SmartScheme = "Kern.Smart";
    public const string ApiTokenScheme = "Kern.ApiToken";
    public const string SessionIdClaimType = "kern:sid";
    public const string ApiTokenIdClaimType = "kern:tid";
    public const string ApiTokenScopeClaimType = "kern:scope";
    public const string WildcardScope = "*";
    public const string ApiTokenPrefix = "kern_pat_";
    public const string EmailVerifyTokenPrefix = "kern_ev_";
    public const string PasswordResetTokenPrefix = "kern_pr_";
    public const string DefaultCookieName = "__kern_session";
    public const string DefaultLoginPath = "/login";
    public const string DefaultApiPrefix = "/api";
    public const string InertiaHeader = "X-Inertia";
    public const string InertiaLocationHeader = "X-Inertia-Location";
}
