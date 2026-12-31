using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;

namespace Kern.Auth;

public static class KernAuthScopeExtensions
{
    /// <summary>
    /// Requires the authenticated principal to satisfy all <paramref name="requiredScopes"/>.
    /// Cookie-authenticated interactive sessions (<c>kern:sid</c> without <c>kern:tid</c>) pass automatically;
    /// API token principals must carry every required scope or the wildcard <c>*</c> scope.
    /// </summary>
    public static AuthorizationPolicyBuilder RequireScope(
        this AuthorizationPolicyBuilder builder,
        params string[] requiredScopes)
    {
        ArgumentNullException.ThrowIfNull(builder);
        string[] validated = ValidateRequiredScopes(requiredScopes);

        return builder
            .RequireAuthenticatedUser()
            .AddRequirements(new KernScopeAuthorizationRequirement(validated, requireApiTokenOnly: false));
    }

    /// <summary>
    /// Requires an authenticated API token (<c>Kern.ApiToken</c>) carrying all <paramref name="requiredScopes"/>
    /// or the wildcard <c>*</c> scope. Cookie-only sessions are rejected.
    /// </summary>
    public static AuthorizationPolicyBuilder RequireApiTokenScope(
        this AuthorizationPolicyBuilder builder,
        params string[] requiredScopes)
    {
        ArgumentNullException.ThrowIfNull(builder);
        string[] validated = ValidateRequiredScopes(requiredScopes);

        return builder
            .AddAuthenticationSchemes(KernAuthDefaults.ApiTokenScheme)
            .RequireAuthenticatedUser()
            .AddRequirements(new KernScopeAuthorizationRequirement(validated, requireApiTokenOnly: true));
    }

    private sealed class KernScopeAuthorizationRequirement :
        AuthorizationHandler<KernScopeAuthorizationRequirement>,
        IAuthorizationRequirement,
        Kern.Core.Authorization.IKernScopeRequirement
    {
        private readonly string[] _scopes;

        public KernScopeAuthorizationRequirement(string[] scopes, bool requireApiTokenOnly)
        {
            _scopes = scopes;
            RequireApiTokenOnly = requireApiTokenOnly;
        }

        public IReadOnlyList<string> Scopes => _scopes;

        public bool RequireApiTokenOnly { get; }

        protected override Task HandleRequirementAsync(
            AuthorizationHandlerContext context,
            KernScopeAuthorizationRequirement requirement)
        {
            if (HasAllScopes(context.User, requirement._scopes, requirement.RequireApiTokenOnly))
            {
                context.Succeed(requirement);
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="principal"/> is an authenticated API token
    /// that grants <paramref name="scope"/> (or wildcard <c>*</c>).
    /// </summary>
    public static bool HasApiTokenScope(this ClaimsPrincipal principal, string scope)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);

        if (principal.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(principal.FindFirstValue(KernAuthDefaults.ApiTokenIdClaimType)))
        {
            return false;
        }

        return HasScopeClaim(principal, scope);
    }

    private static bool HasAllScopes(ClaimsPrincipal principal, string[] requiredScopes, bool requireApiToken)
    {
        if (principal.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        bool isApiToken = !string.IsNullOrWhiteSpace(principal.FindFirstValue(KernAuthDefaults.ApiTokenIdClaimType));
        if (!isApiToken)
        {
            return !requireApiToken;
        }

        foreach (string requiredScope in requiredScopes)
        {
            if (!HasScopeClaim(principal, requiredScope))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasScopeClaim(ClaimsPrincipal principal, string requiredScope)
    {
        foreach (Claim claim in principal.FindAll(KernAuthDefaults.ApiTokenScopeClaimType))
        {
            if (string.Equals(claim.Value, KernAuthDefaults.WildcardScope, StringComparison.Ordinal)
                || string.Equals(claim.Value, requiredScope, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string[] ValidateRequiredScopes(string[] requiredScopes)
    {
        ArgumentNullException.ThrowIfNull(requiredScopes);
        if (requiredScopes.Length == 0)
        {
            throw new ArgumentException("At least one required scope must be specified.", nameof(requiredScopes));
        }

        string[] copy = new string[requiredScopes.Length];
        for (int i = 0; i < requiredScopes.Length; i++)
        {
            string scope = requiredScopes[i];
            if (string.IsNullOrWhiteSpace(scope)
                || scope.Any(static ch => char.IsWhiteSpace(ch) || char.IsControl(ch)))
            {
                throw new ArgumentException(
                    "Each required scope must be a non-empty string without whitespace or control characters.",
                    nameof(requiredScopes));
            }

            copy[i] = scope;
        }

        return copy;
    }
}
