using Microsoft.AspNetCore.Http;

namespace Kern.Auth;

public sealed class KernAuthOptions
{
    /// <summary>
    /// When set, stores auth sessions and Data Protection keys in PostgreSQL for stateless multi-node scaling;
    /// when null, uses in-memory stores for tests and zero-config local development.
    /// </summary>
    public string? PostgresConnectionString { get; set; }

    /// <summary>
    /// Internal test hook to use the injected <see cref="TimeProvider"/> instead of PostgreSQL <c>now()</c>.
    /// </summary>
    internal bool UseClientClock { get; set; }

    public string ApplicationName { get; set; } = "Kern";

    public string CookieName { get; set; } = KernAuthDefaults.DefaultCookieName;

    public string LoginPath { get; set; } = KernAuthDefaults.DefaultLoginPath;

    public string ApiPrefix { get; set; } = KernAuthDefaults.DefaultApiPrefix;

    public TimeSpan SessionLifetime { get; set; } = TimeSpan.FromDays(14);

    public TimeSpan EmailVerificationTokenLifetime { get; set; } = TimeSpan.FromHours(24);

    public TimeSpan PasswordResetTokenLifetime { get; set; } = TimeSpan.FromHours(1);

    public string TotpIssuer { get; set; } = KernAuthDefaults.DefaultTotpIssuer;

    public int TotpAllowedDriftSteps { get; set; } = KernAuthDefaults.DefaultTotpAllowedDriftSteps;

    public int RecoveryCodeCount { get; set; } = KernAuthDefaults.DefaultRecoveryCodeCount;

    public TimeSpan PasskeyChallengeLifetime { get; set; } = KernAuthDefaults.DefaultPasskeyChallengeLifetime;

    public string? PasskeyServerDomain { get; set; }

    public Action<Microsoft.AspNetCore.Identity.IdentityPasskeyOptions>? ConfigurePasskeys { get; set; }

    public bool SlidingExpiration { get; set; } = true;

    public bool RequireHttpsCookie { get; set; }

    public SameSiteMode SameSite { get; set; } = SameSiteMode.Lax;

    /// <summary>
    /// When <c>true</c> (default), automatically records redacted security audit events (sign-in,
    /// sign-out, session revocation, API token create/revoke) whenever <c>IKernAuditLog</c> is registered.
    /// </summary>
    public bool EnableAuditLogging { get; set; } = true;

    private readonly List<KernOAuthProviderOptions> _oauthProviders = [];
    private readonly List<KernOidcProviderOptions> _oidcProviders = [];

    public IReadOnlyList<KernOAuthProviderOptions> OAuthProviders => _oauthProviders;

    public IReadOnlyList<KernOidcProviderOptions> OidcProviders => _oidcProviders;

    public KernAuthOptions AddOAuth(string scheme, Action<KernOAuthProviderOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        string normalizedScheme = scheme ?? string.Empty;
        KernOAuthProviderOptions provider = new()
        {
            Scheme = normalizedScheme,
            CallbackPath = string.IsNullOrWhiteSpace(normalizedScheme)
                ? string.Empty
                : $"/signin-{ToLowerAscii(normalizedScheme)}",
        };

        configure(provider);
        _oauthProviders.Add(provider);
        return this;
    }

    public KernAuthOptions AddOpenIdConnect(string scheme, Action<KernOidcProviderOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        string normalizedScheme = scheme ?? string.Empty;
        KernOidcProviderOptions provider = new()
        {
            Scheme = normalizedScheme,
            CallbackPath = string.IsNullOrWhiteSpace(normalizedScheme)
                ? string.Empty
                : $"/signin-oidc-{ToLowerAscii(normalizedScheme)}",
        };

        configure(provider);
        _oidcProviders.Add(provider);
        return this;
    }

    private static string ToLowerAscii(string value) =>
        string.Create(value.Length, value, static (span, input) =>
        {
            for (int i = 0; i < input.Length; i++)
            {
                span[i] = char.ToLowerInvariant(input[i]);
            }
        });
}
