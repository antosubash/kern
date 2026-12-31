using System.Security.Claims;

namespace Kern.Verify;

public sealed class VerifyPersona
{
    public const string AnonymousName = "anonymous";

    public string Name { get; set; } = string.Empty;

    public bool IsAnonymous { get; set; }

    public string? UserId { get; set; }

    public string? DisplayName { get; set; }

    public string? AuthenticationScheme { get; set; }

    public IList<string> Roles { get; } = [];

    public IDictionary<string, string> Claims { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

    public IDictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public ClaimsPrincipal BuildPrincipal(string defaultScheme)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultScheme);

        if (IsAnonymous)
        {
            return new ClaimsPrincipal(new ClaimsIdentity());
        }

        string scheme = string.IsNullOrWhiteSpace(AuthenticationScheme)
            ? defaultScheme
            : AuthenticationScheme;

        List<Claim> claims = [];

        if (!string.IsNullOrWhiteSpace(UserId))
        {
            claims.Add(new Claim(ClaimTypes.NameIdentifier, UserId));
            claims.Add(new Claim("sub", UserId));
        }

        if (!string.IsNullOrWhiteSpace(DisplayName))
        {
            claims.Add(new Claim(ClaimTypes.Name, DisplayName));
        }
        else if (!string.IsNullOrWhiteSpace(UserId))
        {
            claims.Add(new Claim(ClaimTypes.Name, UserId));
        }

        foreach (string role in Roles)
        {
            if (!string.IsNullOrWhiteSpace(role))
            {
                claims.Add(new Claim(ClaimTypes.Role, role));
            }
        }

        foreach ((string type, string value) in Claims)
        {
            claims.Add(new Claim(type, value));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, scheme));
    }
}

public sealed class AuthMatrixRule
{
    public string Method { get; set; } = "GET";

    public string Pattern { get; set; } = string.Empty;

    public string? SamplePath { get; set; }

    public string? RequestBody { get; set; }

    public string ContentType { get; set; } = "application/json";

    public bool AllowAnonymous { get; set; }

    public bool ExpectInertia { get; set; }

    public IList<string> AllowedPersonas { get; } = [];

    public IList<string> AllowedRoles { get; } = [];

    public int? ExpectedAllowedStatus { get; set; }

    public IDictionary<string, int> PersonaExpectedStatuses { get; } =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Configures fail-closed endpoint authentication and role access matrix verification.
/// </summary>
public sealed class KernAuthMatrixOptions
{
    public bool Enabled { get; set; }

    /// <summary>
    /// When true (default), every non-ignored route in <see cref="Microsoft.AspNetCore.Routing.EndpointDataSource"/>
    /// must be declared in <see cref="Rules"/> or verification fails.
    /// </summary>
    public bool RequireCompleteCoverage { get; set; } = true;

    public string? DefaultAuthenticationScheme { get; set; }

    public string LoginPath { get; set; } = "/login";

    public string ApiPrefix { get; set; } = "/api";

    public IList<string> IgnoredRoutePrefixes { get; } = ["/_kern/", "/_framework/", "/vendor/"];

    public IList<VerifyPersona> Personas { get; } = [];

    public IList<AuthMatrixRule> Rules { get; } = [];

    public IList<ResourceAuthMatrixRule> ResourceRules { get; } = [];

    /// <summary>
    /// Optional custom hook for authenticating a persona's HTTP request (for example, JWT Bearer or API keys).
    /// When null, <see cref="Kern.Verify"/> automatically mints a cookie session using ASP.NET Core's
    /// registered authentication scheme (<c>SignInAsync</c>).
    /// </summary>
    public Func<IServiceProvider, VerifyPersona, HttpRequestMessage, CancellationToken, Task>? AuthenticateRequestAsync { get; set; }

    public KernAuthMatrixOptions AddPersona(string name, Action<VerifyPersona>? configure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        VerifyPersona persona = new()
        {
            Name = name,
            IsAnonymous = string.Equals(name, VerifyPersona.AnonymousName, StringComparison.OrdinalIgnoreCase),
        };

        configure?.Invoke(persona);
        Personas.Add(persona);
        Enabled = true;
        return this;
    }

    public KernAuthMatrixOptions AllowAnonymous(
        string method,
        string pattern,
        string? samplePath = null,
        int? expectedStatus = null,
        string? requestBody = null,
        bool expectInertia = false)
    {
        Rules.Add(new AuthMatrixRule
        {
            Method = method.ToUpperInvariant(),
            Pattern = pattern,
            SamplePath = samplePath,
            ExpectedAllowedStatus = expectedStatus,
            RequestBody = requestBody,
            AllowAnonymous = true,
            ExpectInertia = expectInertia,
        });
        Enabled = true;
        return this;
    }

    public KernAuthMatrixOptions RequireAuthenticated(
        string method,
        string pattern,
        string? samplePath = null,
        int? expectedStatus = null,
        string? requestBody = null,
        bool expectInertia = false)
    {
        Rules.Add(new AuthMatrixRule
        {
            Method = method.ToUpperInvariant(),
            Pattern = pattern,
            SamplePath = samplePath,
            ExpectedAllowedStatus = expectedStatus,
            RequestBody = requestBody,
            AllowAnonymous = false,
            ExpectInertia = expectInertia,
        });
        Enabled = true;
        return this;
    }

    public KernAuthMatrixOptions RequireRoles(
        string method,
        string pattern,
        IEnumerable<string> roles,
        string? samplePath = null,
        int? expectedStatus = null,
        string? requestBody = null,
        bool expectInertia = false)
    {
        ArgumentNullException.ThrowIfNull(roles);

        AuthMatrixRule rule = new()
        {
            Method = method.ToUpperInvariant(),
            Pattern = pattern,
            SamplePath = samplePath,
            ExpectedAllowedStatus = expectedStatus,
            RequestBody = requestBody,
            AllowAnonymous = false,
            ExpectInertia = expectInertia,
        };

        foreach (string role in roles)
        {
            rule.AllowedRoles.Add(role);
        }

        Rules.Add(rule);
        Enabled = true;
        return this;
    }

    public KernAuthMatrixOptions RequirePersonas(
        string method,
        string pattern,
        IEnumerable<string> personas,
        string? samplePath = null,
        int? expectedStatus = null,
        string? requestBody = null,
        bool expectInertia = false)
    {
        ArgumentNullException.ThrowIfNull(personas);

        AuthMatrixRule rule = new()
        {
            Method = method.ToUpperInvariant(),
            Pattern = pattern,
            SamplePath = samplePath,
            ExpectedAllowedStatus = expectedStatus,
            RequestBody = requestBody,
            AllowAnonymous = false,
            ExpectInertia = expectInertia,
        };

        foreach (string persona in personas)
        {
            rule.AllowedPersonas.Add(persona);
        }

        Rules.Add(rule);
        Enabled = true;
        return this;
    }

    public KernAuthMatrixOptions AddResourcePolicy(
        string resource,
        string action,
        string policy,
        Func<IServiceProvider, CancellationToken, Task<object?>> resourceFactory,
        Action<IDictionary<string, bool>> expectations)
    {
        ArgumentNullException.ThrowIfNull(resourceFactory);
        ArgumentNullException.ThrowIfNull(expectations);

        ResourceAuthMatrixRule rule = new()
        {
            Resource = resource,
            Action = action,
            Policy = policy,
            ResourceFactory = resourceFactory,
        };

        expectations(rule.PersonaExpectations);
        ResourceRules.Add(rule);
        Enabled = true;
        return this;
    }
}
