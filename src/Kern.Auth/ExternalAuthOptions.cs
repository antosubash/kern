using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;

namespace Kern.Auth;

/// <summary>
/// Configuration for an external OAuth 2.0 authentication provider backed by ASP.NET Core's
/// built-in <see cref="OAuthHandler{TOptions}"/>.
/// </summary>
public sealed class KernOAuthProviderOptions
{
    public string Scheme { get; internal set; } = string.Empty;

    public string? DisplayName { get; set; }

    public string ClientId { get; set; } = string.Empty;

    public string ClientSecret { get; set; } = string.Empty;

    public string AuthorizationEndpoint { get; set; } = string.Empty;

    public string TokenEndpoint { get; set; } = string.Empty;

    public string? UserInformationEndpoint { get; set; }

    public string CallbackPath { get; set; } = string.Empty;

    public IList<string> Scopes { get; } = [];

    /// <summary>
    /// Optional escape hatch to configure ASP.NET Core's native <see cref="OAuthOptions"/>
    /// directly (for example <c>ClaimActions</c>, <c>Events</c>, or <c>BackchannelHttpHandler</c>).
    /// </summary>
    public Action<OAuthOptions>? Configure { get; set; }
}

/// <summary>
/// Configuration for an external OpenID Connect provider backed by ASP.NET Core's
/// built-in <see cref="OpenIdConnectHandler"/>.
/// </summary>
public sealed class KernOidcProviderOptions
{
    public string Scheme { get; internal set; } = string.Empty;

    public string? DisplayName { get; set; }

    public string Authority { get; set; } = string.Empty;

    public string ClientId { get; set; } = string.Empty;

    public string ClientSecret { get; set; } = string.Empty;

    public string CallbackPath { get; set; } = string.Empty;

    public bool RequireHttpsMetadata { get; set; } = true;

    public IList<string> Scopes { get; } = [];

    /// <summary>
    /// Optional escape hatch to configure ASP.NET Core's native <see cref="OpenIdConnectOptions"/>
    /// directly (for example <c>TokenValidationParameters</c>, <c>Events</c>, or <c>BackchannelHttpHandler</c>).
    /// </summary>
    public Action<OpenIdConnectOptions>? Configure { get; set; }
}
