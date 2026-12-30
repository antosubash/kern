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

    public bool SlidingExpiration { get; set; } = true;

    public bool RequireHttpsCookie { get; set; }

    public SameSiteMode SameSite { get; set; } = SameSiteMode.Lax;
}
