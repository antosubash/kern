using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text;
using Kern.Auth;
using Kern.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Kern.Tests;

public sealed class ExternalAuthOAuthAndOidcTests
{
    private const string _secretSentinel = "oauth-super-secret-value-9912";
    private const string _userinfoSentinel = "https://user:embedded-pass@idp.example/oauth/token";
    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Validator_CollectsAllExternalProviderErrorsWithoutLeakingSecrets()
    {
        KernAuthOptions options = new();

        options.AddOAuth("github", static p =>
        {
            p.ClientId = "";
            p.ClientSecret = "   ";
            p.AuthorizationEndpoint = "not-a-uri";
            p.TokenEndpoint = _userinfoSentinel;
            p.UserInformationEndpoint = "ftp://invalid.example/userinfo";
            p.CallbackPath = "/login";
            p.Scopes.Add("bad scope");
        });

        options.AddOAuth("github", static p =>
        {
            p.ClientId = "dup-client";
            p.ClientSecret = _secretSentinel;
            p.AuthorizationEndpoint = "https://idp.example/authorize";
            p.TokenEndpoint = "https://idp.example/token";
            p.CallbackPath = "/signin-shared";
        });

        options.AddOpenIdConnect("Kern.Cookie", static p =>
        {
            p.Authority = "http://insecure.example";
            p.ClientId = "";
            p.ClientSecret = "";
            p.CallbackPath = "/signin-shared";
            p.RequireHttpsMetadata = true;
            p.Scopes.Add("");
        });

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernAuthValidator.Validate(options));

        Assert.Contains(ex.Errors, static e => e.Contains("ClientId", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("ClientSecret", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("AuthorizationEndpoint", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("embedded userinfo", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("UserInformationEndpoint", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("must not equal LoginPath", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("Duplicate external authentication scheme", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("reserved Kern authentication scheme", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("must use HTTPS when RequireHttpsMetadata is enabled", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("already registered by another external provider", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("Scopes", StringComparison.Ordinal));

        Assert.DoesNotContain(_secretSentinel, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("embedded-pass", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://evil.example/phish", "/account")]
    [InlineData("//evil.example/phish", "/account")]
    [InlineData("/\\evil.example/phish", "/account")]
    [InlineData("/good\r\nSet-Cookie: evil=1", "/account")]
    [InlineData("", "/account")]
    [InlineData(null, "/account")]
    public void RedirectValidator_CreateChallengeProperties_SanitizesUnsafeUrls(string? unsafeTarget, string expected)
    {
        AuthenticationProperties props = KernRedirectValidator.CreateChallengeProperties(unsafeTarget, "/account");
        Assert.Equal(expected, props.RedirectUri);
    }

    [Fact]
    public void RedirectValidator_CreateChallengeProperties_PreservesSafeLocalUrl()
    {
        AuthenticationProperties props = KernRedirectValidator.CreateChallengeProperties("/account?tab=tokens", "/");
        Assert.Equal("/account?tab=tokens", props.RedirectUri);
    }

    [Fact]
    public async Task OAuthCallback_StampsFreshSessionIdAndSanitizesUnsafeReturnUrl()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        const string forgedSessionId = "11111111-1111-1111-1111-111111111111";

        using StubOAuthBackchannelHandler backchannel = new();

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(timeProvider);
        builder.Services.AddKernAuth(auth =>
        {
            auth.ApplicationName = "OAuthTestApp";
            auth.AddOAuth("github", oauth =>
            {
                oauth.ClientId = "github-client-id";
                oauth.ClientSecret = "github-client-secret";
                oauth.AuthorizationEndpoint = "https://idp.example/oauth/authorize";
                oauth.TokenEndpoint = "https://idp.example/oauth/token";
                oauth.Scopes.Add("read:user");
                oauth.Configure = native =>
                {
                    native.BackchannelHttpHandler = backchannel;
                    native.Events.OnCreatingTicket = ctx =>
                    {
                        ClaimsIdentity identity = ctx.Identity!;
                        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, "github-user-42"));
                        identity.AddClaim(new Claim(ClaimTypes.Name, "Octocat"));
                        // Simulate a forged/pre-existing kern:sid claim to verify fixation protection.
                        identity.AddClaim(new Claim(KernAuthDefaults.SessionIdClaimType, forgedSessionId));
                        return Task.CompletedTask;
                    };
                };
            });
        });

        await using WebApplication app = builder.Build();
        app.UseKernAuth();

        app.MapGet("/external/github", static (HttpContext ctx) =>
        {
            // Deliberately pass an unsafe returnUrl directly without calling CreateChallengeProperties
            // to verify KernExternalAuthWiring enforces KernRedirectValidator on callback.
            AuthenticationProperties props = new() { RedirectUri = "https://evil.example/steal" };
            return Results.Challenge(props, ["github"]);
        });

        app.MapGet("/api/whoami", static (ClaimsPrincipal user) => Results.Ok(new
        {
            userId = user.FindFirstValue(ClaimTypes.NameIdentifier),
            sessionId = user.FindFirstValue(KernAuthDefaults.SessionIdClaimType),
        })).RequireAuthorization();

        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();

        // Step 1: Challenge redirects to AuthorizationEndpoint with state & correlation cookie.
        using HttpResponseMessage challengeResp = await client.GetAsync(new Uri("/external/github", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.Redirect, challengeResp.StatusCode);

        Uri authorizeUri = challengeResp.Headers.Location!;
        Assert.Equal("idp.example", authorizeUri.Host);
        Dictionary<string, StringValues> query = QueryHelpers.ParseQuery(authorizeUri.Query);
        string state = query["state"].ToString();
        Assert.False(string.IsNullOrWhiteSpace(state));

        string correlationCookie = ExtractAllCookiePairs(challengeResp);

        // Step 2: Callback exchanges code, stamps fresh kern:sid, sanitizes RedirectUri to "/", and issues Kern.Cookie.
        using HttpRequestMessage callbackReq = new(
            HttpMethod.Get,
            new Uri($"/signin-github?code=test-code-123&state={Uri.EscapeDataString(state)}", UriKind.Relative));
        callbackReq.Headers.Add("Cookie", correlationCookie);

        using HttpResponseMessage callbackResp = await client.SendAsync(callbackReq, ct);
        Assert.Equal(HttpStatusCode.Redirect, callbackResp.StatusCode);
        Assert.Equal("/", callbackResp.Headers.Location?.OriginalString);

        string sessionCookie = ExtractSessionCookiePair(callbackResp);

        // Step 3: Authenticated request uses the new session cookie and has a fresh kern:sid != forgedSessionId.
        using HttpRequestMessage whoamiReq = new(HttpMethod.Get, new Uri("/api/whoami", UriKind.Relative));
        whoamiReq.Headers.Add("Cookie", sessionCookie);

        using HttpResponseMessage whoamiResp = await client.SendAsync(whoamiReq, ct);
        Assert.Equal(HttpStatusCode.OK, whoamiResp.StatusCode);
        string whoamiBody = await whoamiResp.Content.ReadAsStringAsync(ct);
        Assert.Contains("github-user-42", whoamiBody, StringComparison.Ordinal);
        Assert.DoesNotContain(forgedSessionId, whoamiBody, StringComparison.Ordinal);

        IAuthSessionStore sessionStore = app.Services.GetRequiredService<IAuthSessionStore>();
        IReadOnlyList<AuthSessionSummary> activeSessions = await sessionStore.ListActiveAsync("github-user-42", 10, ct);
        AuthSessionSummary persisted = Assert.Single(activeSessions);
        Assert.NotEqual(Guid.Parse(forgedSessionId, CultureInfo.InvariantCulture), persisted.SessionId);
        Assert.Contains(persisted.SessionId.ToString("D", CultureInfo.InvariantCulture), whoamiBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OidcProvider_WiresPkceAuthorizationCodeChallengeAndRegistersScheme()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(timeProvider);
        builder.Services.AddKernAuth(auth =>
        {
            auth.ApplicationName = "OidcTestApp";
            auth.AddOpenIdConnect("entra", oidc =>
            {
                oidc.DisplayName = "Microsoft Entra";
                oidc.Authority = "http://idp.local";
                oidc.RequireHttpsMetadata = false;
                oidc.ClientId = "oidc-client-id";
                oidc.ClientSecret = "oidc-client-secret";
                oidc.Scopes.Add("email");
                oidc.Configure = native =>
                {
                    native.Configuration = new OpenIdConnectConfiguration
                    {
                        Issuer = "http://idp.local",
                        AuthorizationEndpoint = "http://idp.local/connect/authorize",
                        TokenEndpoint = "http://idp.local/connect/token",
                    };
                };
            });
        });

        await using WebApplication app = builder.Build();
        app.UseKernAuth();

        app.MapGet("/external/entra", static () =>
            Results.Challenge(KernRedirectValidator.CreateChallengeProperties("/account"), ["entra"]));

        await app.StartAsync(ct);

        IAuthenticationSchemeProvider schemeProvider = app.Services.GetRequiredService<IAuthenticationSchemeProvider>();
        AuthenticationScheme? scheme = await schemeProvider.GetSchemeAsync("entra");
        Assert.NotNull(scheme);
        Assert.Equal("Microsoft Entra", scheme.DisplayName);

        using HttpClient client = app.GetTestClient();
        using HttpResponseMessage challengeResp = await client.GetAsync(new Uri("/external/entra", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.Redirect, challengeResp.StatusCode);

        Uri authorizeUri = challengeResp.Headers.Location!;
        Assert.Equal("idp.local", authorizeUri.Host);
        Dictionary<string, StringValues> query = QueryHelpers.ParseQuery(authorizeUri.Query);
        Assert.Equal("code", query["response_type"].ToString());
        Assert.Equal("S256", query["code_challenge_method"].ToString());
        Assert.False(string.IsNullOrWhiteSpace(query["code_challenge"].ToString()));
        Assert.Contains("email", query["scope"].ToString(), StringComparison.Ordinal);
    }

    private static string ExtractAllCookiePairs(HttpResponseMessage response)
    {
        List<string> pairs = [];
        foreach (string header in response.Headers.GetValues("Set-Cookie"))
        {
            int semicolon = header.IndexOf(';', StringComparison.Ordinal);
            pairs.Add(semicolon > 0 ? header[..semicolon] : header);
        }

        return string.Join("; ", pairs);
    }

    private static string ExtractSessionCookiePair(HttpResponseMessage response)
    {
        string setCookie = response.Headers.GetValues("Set-Cookie")
            .First(static header => header.StartsWith($"{KernAuthDefaults.DefaultCookieName}=", StringComparison.Ordinal));
        int semicolon = setCookie.IndexOf(';', StringComparison.Ordinal);
        return semicolon > 0 ? setCookie[..semicolon] : setCookie;
    }

    private sealed class StubOAuthBackchannelHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage response = new(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"access_token":"stub-access-token","token_type":"Bearer","expires_in":3600}""",
                    Encoding.UTF8,
                    "application/json"),
            };

            return Task.FromResult(response);
        }
    }
}
