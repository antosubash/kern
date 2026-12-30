using System.Diagnostics;
using Kern.Core.Diagnostics;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Kern.Auth;

internal static class KernExternalAuthWiring
{
    public static void RegisterProviders(
        IServiceCollection services,
        AuthenticationBuilder authBuilder,
        KernAuthOptions options)
    {
        foreach (KernOAuthProviderOptions provider in options.OAuthProviders)
        {
            string displayName = string.IsNullOrWhiteSpace(provider.DisplayName)
                ? provider.Scheme
                : provider.DisplayName;

            authBuilder.AddOAuth(provider.Scheme, displayName, oauth =>
            {
                oauth.SignInScheme = KernAuthDefaults.AuthenticationScheme;
                oauth.ClientId = provider.ClientId;
                oauth.ClientSecret = provider.ClientSecret;
                oauth.AuthorizationEndpoint = provider.AuthorizationEndpoint;
                oauth.TokenEndpoint = provider.TokenEndpoint;
                oauth.CallbackPath = provider.CallbackPath;

                if (!string.IsNullOrWhiteSpace(provider.UserInformationEndpoint))
                {
                    oauth.UserInformationEndpoint = provider.UserInformationEndpoint;
                }

                oauth.CorrelationCookie.HttpOnly = true;
                oauth.CorrelationCookie.SecurePolicy = options.RequireHttpsCookie
                    ? CookieSecurePolicy.Always
                    : CookieSecurePolicy.SameAsRequest;

                foreach (string scope in provider.Scopes)
                {
                    oauth.Scope.Add(scope);
                }

                provider.Configure?.Invoke(oauth);

                WrapOAuthEvents(oauth);
            });

            services.AddOptions<OAuthOptions>(provider.Scheme)
                .Configure<TimeProvider>(static (oauth, timeProvider) =>
                {
                    oauth.TimeProvider = timeProvider;
                });
        }

        foreach (KernOidcProviderOptions provider in options.OidcProviders)
        {
            string displayName = string.IsNullOrWhiteSpace(provider.DisplayName)
                ? provider.Scheme
                : provider.DisplayName;

            authBuilder.AddOpenIdConnect(provider.Scheme, displayName, oidc =>
            {
                oidc.SignInScheme = KernAuthDefaults.AuthenticationScheme;
                oidc.Authority = provider.Authority;
                oidc.ClientId = provider.ClientId;
                oidc.ClientSecret = provider.ClientSecret;
                oidc.CallbackPath = provider.CallbackPath;
                oidc.RequireHttpsMetadata = provider.RequireHttpsMetadata;
                oidc.ResponseType = OpenIdConnectResponseType.Code;
                oidc.UsePkce = true;

                oidc.CorrelationCookie.HttpOnly = true;
                oidc.CorrelationCookie.SecurePolicy = options.RequireHttpsCookie
                    ? CookieSecurePolicy.Always
                    : CookieSecurePolicy.SameAsRequest;
                oidc.NonceCookie.HttpOnly = true;
                oidc.NonceCookie.SecurePolicy = options.RequireHttpsCookie
                    ? CookieSecurePolicy.Always
                    : CookieSecurePolicy.SameAsRequest;

                foreach (string scope in provider.Scopes)
                {
                    if (!oidc.Scope.Contains(scope))
                    {
                        oidc.Scope.Add(scope);
                    }
                }

                provider.Configure?.Invoke(oidc);

                WrapOidcEvents(oidc);
            });

            services.AddOptions<OpenIdConnectOptions>(provider.Scheme)
                .Configure<TimeProvider>(static (oidc, timeProvider) =>
                {
                    oidc.TimeProvider = timeProvider;
                });
        }
    }

    private static void WrapOAuthEvents(OAuthOptions oauth)
    {
        Func<RedirectContext<OAuthOptions>, Task> innerRedirect = oauth.Events.OnRedirectToAuthorizationEndpoint;
        oauth.Events.OnRedirectToAuthorizationEndpoint = context =>
        {
            SanitizePropertiesRedirect(context.Properties);
            return innerRedirect(context);
        };

        Func<TicketReceivedContext, Task> innerTicketReceived = oauth.Events.OnTicketReceived;
        oauth.Events.OnTicketReceived = async context =>
        {
            await innerTicketReceived(context);
            FinalizeExternalTicket(context);
        };
    }

    private static void WrapOidcEvents(OpenIdConnectOptions oidc)
    {
        Func<RedirectContext, Task> innerRedirect = oidc.Events.OnRedirectToIdentityProvider;
        oidc.Events.OnRedirectToIdentityProvider = context =>
        {
            SanitizePropertiesRedirect(context.Properties);
            return innerRedirect(context);
        };

        Func<TicketReceivedContext, Task> innerTicketReceived = oidc.Events.OnTicketReceived;
        oidc.Events.OnTicketReceived = async context =>
        {
            await innerTicketReceived(context);
            FinalizeExternalTicket(context);
        };
    }

    private static void SanitizePropertiesRedirect(AuthenticationProperties? properties)
    {
        if (properties is null || string.IsNullOrEmpty(properties.RedirectUri))
        {
            return;
        }

        properties.RedirectUri = KernRedirectValidator.SanitizeReturnUrl(properties.RedirectUri, "/");
    }

    private static void FinalizeExternalTicket(TicketReceivedContext context)
    {
        context.ReturnUri = KernRedirectValidator.SanitizeReturnUrl(context.ReturnUri, "/");

        if (context.Principal is not null)
        {
            // Always stamp a fresh kern:sid claim on external sign-in to prevent session fixation.
            context.Principal = KernSessionManager.StampSessionId(context.Principal, Guid.CreateVersion7());
        }

        using Activity? activity = KernDiagnostics.AuthSource.StartActivity("kern.auth.external_sign_in");
        activity?.SetTag("kern.auth.action", "external_sign_in");

        TagList tags = new() { { "kern.auth.action", "external_sign_in" } };
        KernDiagnostics.AuthEvents.Add(1, tags);
    }
}
