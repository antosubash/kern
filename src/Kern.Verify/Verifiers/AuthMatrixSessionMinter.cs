using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Kern.Verify.Verifiers;

/// <summary>
/// Mints isolated per-run authentication cookies for test personas using ASP.NET Core's real
/// <see cref="IAuthenticationService"/> pipeline (including <c>Kern.Auth</c> ticket stores and Data Protection).
/// </summary>
internal sealed class AuthMatrixSessionMinter
{
    private readonly KernAuthMatrixOptions _options;
    private readonly Dictionary<string, string> _cookieHeaderCache = new(StringComparer.OrdinalIgnoreCase);

    public AuthMatrixSessionMinter(KernAuthMatrixOptions options)
    {
        _options = options;
    }

    public async Task ApplyAuthenticationAsync(
        IServiceProvider services,
        VerifyPersona persona,
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        foreach ((string headerName, string headerValue) in persona.Headers)
        {
            request.Headers.TryAddWithoutValidation(headerName, headerValue);
        }

        if (persona.IsAnonymous)
        {
            return;
        }

        if (_options.AuthenticateRequestAsync is not null)
        {
            await _options.AuthenticateRequestAsync(services, persona, request, cancellationToken);
            return;
        }

        if (!_cookieHeaderCache.TryGetValue(persona.Name, out string? cookieHeader))
        {
            cookieHeader = await MintCookieHeaderAsync(services, persona, cancellationToken);
            _cookieHeaderCache[persona.Name] = cookieHeader;
        }

        if (!string.IsNullOrEmpty(cookieHeader))
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        }
    }

    private async Task<string> MintCookieHeaderAsync(
        IServiceProvider services,
        VerifyPersona persona,
        CancellationToken cancellationToken)
    {
        IAuthenticationSchemeProvider? schemeProvider = services.GetService<IAuthenticationSchemeProvider>();
        if (schemeProvider is null)
        {
            throw new InvalidOperationException(
                $"Cannot authenticate persona '{persona.Name}': no IAuthenticationSchemeProvider is registered and AuthMatrix.AuthenticateRequestAsync is not set.");
        }

        string? scheme = !string.IsNullOrWhiteSpace(persona.AuthenticationScheme)
            ? persona.AuthenticationScheme
            : _options.DefaultAuthenticationScheme;

        if (string.IsNullOrWhiteSpace(scheme))
        {
            AuthenticationScheme? defaultSignIn = await schemeProvider.GetDefaultSignInSchemeAsync()
                ?? await schemeProvider.GetDefaultAuthenticateSchemeAsync();
            scheme = defaultSignIn?.Name;
        }

        if (string.IsNullOrWhiteSpace(scheme))
        {
            throw new InvalidOperationException(
                $"Cannot authenticate persona '{persona.Name}': no default authentication/sign-in scheme is configured.");
        }

        await using AsyncServiceScope signInScope = services.CreateAsyncScope();

        Kern.Core.Permissions.IKernPermissionManager? permissionManager =
            signInScope.ServiceProvider.GetService<Kern.Core.Permissions.IKernPermissionManager>();
        if (permissionManager is not null && !string.IsNullOrWhiteSpace(persona.UserId))
        {
            await permissionManager.SyncDeclaredRolesAsync(cancellationToken);
            foreach (string roleName in persona.Roles)
            {
                if (Kern.Core.Permissions.KernPermissionValidation.TryValidateRoleName(roleName, out _))
                {
                    _ = await permissionManager.AssignRoleAsync(
                        persona.UserId,
                        new Kern.Core.Permissions.KernRole(roleName),
                        cancellationToken);
                }
            }
        }

        ClaimsPrincipal principal = persona.BuildPrincipal(scheme);
        CapturingHttpResponseFeature responseFeature = new();
        Microsoft.AspNetCore.Http.Features.FeatureCollection features = new();
        features.Set<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>(
            new Microsoft.AspNetCore.Http.Features.HttpRequestFeature
            {
                Scheme = "http",
                Method = "POST",
                Path = "/_kern/verify/signin",
            });
        features.Set<Microsoft.AspNetCore.Http.Features.IHttpResponseFeature>(responseFeature);

        DefaultHttpContext httpContext = new(features)
        {
            RequestServices = signInScope.ServiceProvider,
        };
        httpContext.Request.Host = new HostString("localhost");

        await httpContext.SignInAsync(scheme, principal, new AuthenticationProperties());
        await responseFeature.FireOnStartingAsync();

        StringValues setCookies = responseFeature.Headers.SetCookie;
        if (setCookies.Count == 0)
        {
            throw new InvalidOperationException(
                $"Signing in persona '{persona.Name}' with scheme '{scheme}' did not produce any Set-Cookie header. Provide AuthMatrix.AuthenticateRequestAsync for non-cookie schemes.");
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

        return string.Join("; ", pairs);
    }

    private sealed class CapturingHttpResponseFeature : Microsoft.AspNetCore.Http.Features.HttpResponseFeature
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
