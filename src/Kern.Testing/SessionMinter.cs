using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Kern.Testing;

/// <summary>
/// Mints real authentication cookies through ASP.NET Core's <see cref="IAuthenticationService"/> pipeline
/// without coupling to any specific auth store or cookie format.
/// </summary>
internal static class SessionMinter
{
    public static async Task<string> MintCookieHeaderAsync(
        IServiceProvider services,
        string userId,
        string? displayName,
        IReadOnlyList<string>? roles,
        IReadOnlyList<Claim>? claims,
        string? authenticationScheme,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        cancellationToken.ThrowIfCancellationRequested();

        ValidateRoles(roles);
        ValidateClaims(claims);

        IAuthenticationSchemeProvider? schemeProvider = services.GetService<IAuthenticationSchemeProvider>();
        if (schemeProvider is null)
        {
            throw new InvalidOperationException(
                "Cannot sign in a test user: no IAuthenticationSchemeProvider is registered in this application.");
        }

        string? scheme = authenticationScheme;
        if (string.IsNullOrWhiteSpace(scheme))
        {
            AuthenticationScheme? defaultSignIn = await schemeProvider.GetDefaultSignInSchemeAsync()
                ?? await schemeProvider.GetDefaultAuthenticateSchemeAsync();
            scheme = defaultSignIn?.Name;
        }

        if (string.IsNullOrWhiteSpace(scheme))
        {
            throw new InvalidOperationException(
                "Cannot sign in a test user: no default authentication or sign-in scheme is configured.");
        }

        ClaimsPrincipal principal = BuildPrincipal(scheme, userId, displayName, roles, claims);

        await using AsyncServiceScope signInScope = services.CreateAsyncScope();
        CapturingHttpResponseFeature responseFeature = new();
        FeatureCollection features = new();
        features.Set<IHttpRequestFeature>(new HttpRequestFeature
        {
            Scheme = "http",
            Method = "POST",
            Path = "/_kern/testing/signin",
        });
        features.Set<IHttpResponseFeature>(responseFeature);

        DefaultHttpContext httpContext = new(features)
        {
            RequestServices = signInScope.ServiceProvider,
            RequestAborted = cancellationToken,
        };
        httpContext.Request.Host = new HostString("localhost");

        await httpContext.SignInAsync(scheme, principal, new AuthenticationProperties());
        await responseFeature.FireOnStartingAsync();

        StringValues setCookies = responseFeature.Headers.SetCookie;
        if (setCookies.Count == 0)
        {
            throw new InvalidOperationException(
                $"Signing in with scheme '{scheme}' did not produce a Set-Cookie header.");
        }

        List<string> pairs = [];
        foreach (string? rawCookie in setCookies)
        {
            if (string.IsNullOrWhiteSpace(rawCookie))
            {
                continue;
            }

            int separatorIndex = rawCookie.IndexOf(';', StringComparison.Ordinal);
            string pair = separatorIndex >= 0 ? rawCookie[..separatorIndex].Trim() : rawCookie.Trim();
            if (pair.Length > 0)
            {
                pairs.Add(pair);
            }
        }

        if (pairs.Count == 0)
        {
            throw new InvalidOperationException(
                $"Signing in with scheme '{scheme}' produced only empty cookie headers.");
        }

        return string.Join("; ", pairs);
    }

    private static ClaimsPrincipal BuildPrincipal(
        string scheme,
        string userId,
        string? displayName,
        IReadOnlyList<string>? roles,
        IReadOnlyList<Claim>? claims)
    {
        List<Claim> principalClaims =
        [
            new(ClaimTypes.NameIdentifier, userId.Trim()),
        ];

        if (!string.IsNullOrWhiteSpace(displayName))
        {
            principalClaims.Add(new Claim(ClaimTypes.Name, displayName.Trim()));
        }

        if (roles is not null)
        {
            foreach (string role in roles)
            {
                principalClaims.Add(new Claim(ClaimTypes.Role, role.Trim()));
            }
        }

        if (claims is not null)
        {
            principalClaims.AddRange(claims);
        }

        ClaimsIdentity identity = new(principalClaims, scheme);
        return new ClaimsPrincipal(identity);
    }

    private static void ValidateRoles(IReadOnlyList<string>? roles)
    {
        if (roles is null)
        {
            return;
        }

        for (int index = 0; index < roles.Count; index++)
        {
            if (string.IsNullOrWhiteSpace(roles[index]))
            {
                throw new ArgumentException($"Role at index {index} must not be null or whitespace.", nameof(roles));
            }
        }
    }

    private static void ValidateClaims(IReadOnlyList<Claim>? claims)
    {
        if (claims is null)
        {
            return;
        }

        for (int index = 0; index < claims.Count; index++)
        {
            if (claims[index] is null)
            {
                throw new ArgumentException($"Claim at index {index} must not be null.", nameof(claims));
            }
        }
    }

    private sealed class CapturingHttpResponseFeature : HttpResponseFeature
    {
        private readonly List<(Func<object, Task> Callback, object State)> _onStarting = [];

        public override void OnStarting(Func<object, Task> callback, object state) =>
            _onStarting.Add((callback, state));

        public async Task FireOnStartingAsync()
        {
            for (int index = _onStarting.Count - 1; index >= 0; index--)
            {
                (Func<object, Task> callback, object state) = _onStarting[index];
                await callback(state);
            }
        }
    }
}
