namespace Kern.Core.Security;

/// <summary>
/// Configuration options for <see cref="KernSecurityPackage"/> covering fail-closed HTTP security
/// headers, per-request Content-Security-Policy (CSP) nonces, and strictly validated ASP.NET Core CORS policies.
/// </summary>
public sealed class KernSecurityHeadersOptions
{
    public const string DefaultReferrerPolicy = "strict-origin-when-cross-origin";
    public const string DefaultFrameOptions = "DENY";
    public const string DefaultPermissionsPolicy = "camera=(), microphone=(), geolocation=()";

    public bool EnableContentTypeOptions { get; set; } = true;

    public string? ReferrerPolicy { get; set; } = DefaultReferrerPolicy;

    public string? FrameOptions { get; set; } = DefaultFrameOptions;

    public string? PermissionsPolicy { get; set; } = DefaultPermissionsPolicy;

    public bool EnableHstsInProduction { get; set; } = true;

    public TimeSpan HstsMaxAge { get; set; } = TimeSpan.FromDays(365);

    public bool HstsIncludeSubDomains { get; set; } = true;

    public bool HstsPreload { get; set; }

    public KernCspOptions ContentSecurityPolicy { get; } = new();

    public IList<KernCorsPolicyOptions> CorsPolicies { get; } = [];

    public string? DefaultCorsPolicyName { get; set; }

    public KernSecurityHeadersOptions AddCorsPolicy(string name, Action<KernCorsPolicyOptions> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(configure);

        KernCorsPolicyOptions policy = new() { Name = name };
        configure(policy);
        CorsPolicies.Add(policy);
        return this;
    }
}

/// <summary>
/// Content-Security-Policy directives with strict safe defaults and per-request nonce support.
/// </summary>
public sealed class KernCspOptions
{
    public bool Enabled { get; set; } = true;

    public bool ReportOnly { get; set; }

    public bool UseNonces { get; set; } = true;

    /// <summary>
    /// Must be explicitly set to true before adding <c>'unsafe-eval'</c> to any directive (Rule 11).
    /// </summary>
    public bool AllowUnsafeEval { get; set; }

    /// <summary>
    /// Must be explicitly set to true before adding wildcard <c>*</c> to any directive (Rule 11).
    /// </summary>
    public bool AllowWildcardSources { get; set; }

    public IList<string> DefaultSrc { get; } = ["'self'"];

    public IList<string> ScriptSrc { get; } = ["'self'"];

    public IList<string> StyleSrc { get; } = ["'self'"];

    public IList<string> ImgSrc { get; } = ["'self'", "data:"];

    public IList<string> FontSrc { get; } = ["'self'"];

    public IList<string> ConnectSrc { get; } = ["'self'"];

    public IList<string> ObjectSrc { get; } = ["'none'"];

    public IList<string> BaseUri { get; } = ["'self'"];

    public IList<string> FormAction { get; } = ["'self'"];

    public IList<string> FrameAncestors { get; } = ["'none'"];

    /// <summary>
    /// Extra script-src origins merged only in Development (for example, Vite HMR dev server).
    /// Ignored in non-Development environments.
    /// </summary>
    public IList<string> DevelopmentExtraScriptSrc { get; } = [];

    /// <summary>
    /// Extra style-src origins merged only in Development.
    /// </summary>
    public IList<string> DevelopmentExtraStyleSrc { get; } = [];

    /// <summary>
    /// Extra connect-src origins merged only in Development (for example, Vite WebSocket HMR).
    /// </summary>
    public IList<string> DevelopmentExtraConnectSrc { get; } = [];

    public string? ReportEndpoint { get; set; }
}

/// <summary>
/// Strictly validated CORS policy definition registered onto ASP.NET Core's native <c>AddCors</c>.
/// </summary>
public sealed class KernCorsPolicyOptions
{
    public string Name { get; set; } = string.Empty;

    public bool AllowAnyOrigin { get; set; }

    public IList<string> AllowedOrigins { get; } = [];

    public IList<string> AllowedMethods { get; } = ["GET", "POST", "PUT", "PATCH", "DELETE", "OPTIONS"];

    public IList<string> AllowedHeaders { get; } = ["Content-Type", "Authorization", "X-Requested-With", "Idempotency-Key"];

    public IList<string> ExposedHeaders { get; } = [];

    public bool AllowCredentials { get; set; }

    public TimeSpan? PreflightMaxAge { get; set; }
}
