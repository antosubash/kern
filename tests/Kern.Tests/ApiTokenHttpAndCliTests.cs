using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Kern.Auth;
using Kern.Core;
using Kern.Core.Diagnostics;
using Kern.Data.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class ApiTokenHttpAndCliTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] _tokensArgs = ["auth:tokens"];
    private static readonly string[] _tokensFilterArgs = ["auth:tokens", "--user", "alice", "--limit", "1"];
    private static readonly string[] _tokensEqualsArgs = ["auth:tokens", "--user=alice", "--limit=2"];
    private static readonly string[] _revokeBobArgs = ["auth:token-revoke", "--user", "bob"];
    private static readonly string[] _tasksReadScope = ["tasks:read"];

    [Fact]
    public async Task BearerAuth_ValidTokenAuthenticatesEnforcesScopesAndHandlesExpiration()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);

        await using WebApplication app = await StartTokenTestAppAsync(postgresConnectionString: null, timeProvider, ct);
        using HttpClient client = app.GetTestClient();

        IKernApiTokenManager tokenManager = app.Services.GetRequiredService<IKernApiTokenManager>();
        IssuedApiToken readOnly = await tokenManager.CreateTokenAsync(
            "alice",
            "Read Only",
            ["tasks:read"],
            TimeSpan.FromMinutes(30),
            ct);
        IssuedApiToken wildcard = await tokenManager.CreateTokenAsync(
            "admin-1",
            "Full Access",
            ["*"],
            lifetime: null,
            ct);

        Assert.StartsWith(KernAuthDefaults.ApiTokenPrefix, readOnly.PlaintextToken, StringComparison.Ordinal);

        // Valid scoped token accesses matching scope and updates last_used_at.
        using (HttpRequestMessage req = new(HttpMethod.Get, new Uri("/api/read", UriKind.Relative)))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", readOnly.PlaintextToken);
            using HttpResponseMessage resp = await client.SendAsync(req, ct);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            string body = await resp.Content.ReadAsStringAsync(ct);
            Assert.Contains("alice", body, StringComparison.Ordinal);
        }

        IReadOnlyList<ApiTokenSummary> afterUse = await tokenManager.ListActiveTokensAsync("alice", 10, ct);
        ApiTokenSummary usedSummary = Assert.Single(afterUse);
        Assert.Equal(_fixedNow, usedSummary.LastUsedAt);

        // Wrong scope returns 403 Forbidden with insufficient_scope and does not leak token.
        using (HttpRequestMessage req = new(HttpMethod.Post, new Uri("/api/write", UriKind.Relative)))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", readOnly.PlaintextToken);
            using HttpResponseMessage resp = await client.SendAsync(req, ct);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            string wwwAuth = Assert.Single(resp.Headers.GetValues("WWW-Authenticate"));
            Assert.Contains("insufficient_scope", wwwAuth, StringComparison.Ordinal);
            string body = await resp.Content.ReadAsStringAsync(ct);
            Assert.DoesNotContain(readOnly.PlaintextToken, body, StringComparison.Ordinal);
        }

        // Wildcard token passes both read and write API-token-only endpoints.
        using (HttpRequestMessage req = new(HttpMethod.Post, new Uri("/api/token-only-write", UriKind.Relative)))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", wildcard.PlaintextToken);
            using HttpResponseMessage resp = await client.SendAsync(req, ct);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        // Expired token returns 401 Unauthorized.
        timeProvider.Advance(TimeSpan.FromMinutes(31));
        using (HttpRequestMessage req = new(HttpMethod.Get, new Uri("/api/read", UriKind.Relative)))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", readOnly.PlaintextToken);
            using HttpResponseMessage resp = await client.SendAsync(req, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            string wwwAuth = Assert.Single(resp.Headers.GetValues("WWW-Authenticate"));
            Assert.Contains("invalid_token", wwwAuth, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("Bearer")]
    [InlineData("Bearer   ")]
    [InlineData("Basic dXNlcjpwYXNz")]
    [InlineData("Bearer token with spaces")]
    [InlineData("Bearer not-a-valid-kern-token-secret")]
    [InlineData("Token kern_pat_0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    public async Task BearerAuth_MalformedOrUnknownHeadersReturn401WithoutEchoingHeader(string headerValue)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);

        await using WebApplication app = await StartTokenTestAppAsync(postgresConnectionString: null, timeProvider, ct);
        using HttpClient client = app.GetTestClient();

        using HttpRequestMessage req = new(HttpMethod.Get, new Uri("/api/read", UriKind.Relative));
        Assert.True(req.Headers.TryAddWithoutValidation("Authorization", headerValue));

        using HttpResponseMessage resp = await client.SendAsync(req, ct);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);

        string body = await resp.Content.ReadAsStringAsync(ct);
        string wwwAuth = string.Join(" ", resp.Headers.GetValues("WWW-Authenticate"));
        Assert.DoesNotContain(headerValue, body, StringComparison.Ordinal);
        Assert.True(
            string.Equals(wwwAuth, "Bearer error=\"invalid_request\"", StringComparison.Ordinal)
            || string.Equals(wwwAuth, "Bearer error=\"invalid_token\"", StringComparison.Ordinal),
            $"Unexpected WWW-Authenticate header: {wwwAuth}");
    }

    [Fact]
    public async Task BearerAuth_CookieSessionAllowedOnRequireScopeButRejectedOnRequireApiTokenScope()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);

        await using WebApplication app = await StartTokenTestAppAsync(postgresConnectionString: null, timeProvider, ct);
        using HttpClient client = app.GetTestClient();

        using HttpResponseMessage loginResp = await client.PostAsync(new Uri("/test-login", UriKind.Relative), content: null, ct);
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);
        string cookieHeader = ExtractCookiePair(loginResp);

        using (HttpRequestMessage req = new(HttpMethod.Post, new Uri("/api/write", UriKind.Relative)))
        {
            req.Headers.Add("Cookie", cookieHeader);
            using HttpResponseMessage resp = await client.SendAsync(req, ct);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        using (HttpRequestMessage req = new(HttpMethod.Post, new Uri("/api/token-only-write", UriKind.Relative)))
        {
            req.Headers.Add("Cookie", cookieHeader);
            using HttpResponseMessage resp = await client.SendAsync(req, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }
    }

    [Fact]
    public async Task MultiNodePostgres_TokenCreatedOnNode1AuthenticatesAndRevokesImmediatelyOnNode2()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: ct);

        await using WebApplication node1 = await StartTokenTestAppAsync(database.ConnectionString, TimeProvider.System, ct);
        await using WebApplication node2 = await StartTokenTestAppAsync(database.ConnectionString, TimeProvider.System, ct);

        using HttpClient node2Client = node2.GetTestClient();
        IKernApiTokenManager node1Tokens = node1.Services.GetRequiredService<IKernApiTokenManager>();

        IssuedApiToken issued = await node1Tokens.CreateTokenAsync(
            "multi-node-user",
            "Cluster Token",
            ["tasks:read"],
            TimeSpan.FromHours(1),
            ct);

        using (HttpRequestMessage req = new(HttpMethod.Get, new Uri("/api/read", UriKind.Relative)))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issued.PlaintextToken);
            using HttpResponseMessage resp = await node2Client.SendAsync(req, ct);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        // Revoke on node1 -> node2 immediately rejects the token.
        Assert.True(await node1Tokens.RevokeTokenAsync(issued.Token.TokenId, ct));

        using (HttpRequestMessage req = new(HttpMethod.Get, new Uri("/api/read", UriKind.Relative)))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issued.PlaintextToken);
            using HttpResponseMessage resp = await node2Client.SendAsync(req, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }
    }

    [Fact]
    public async Task TokenDiagnostics_RedactsPlaintextTokenHashAndUserId()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        ConcurrentQueue<Activity> activities = new();

        using ActivityListener listener = new()
        {
            ShouldListenTo = static source => string.Equals(source.Name, KernDiagnostics.AuthName, StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        await using WebApplication app = await StartTokenTestAppAsync(postgresConnectionString: null, timeProvider, ct);
        IKernApiTokenManager tokenManager = app.Services.GetRequiredService<IKernApiTokenManager>();

        const string secretUserId = "private-user-8842";
        IssuedApiToken issued = await tokenManager.CreateTokenAsync(secretUserId, "Secret Token", ["tasks:read"], null, ct);
        _ = await tokenManager.RevokeTokenAsync(issued.Token.TokenId, ct);

        Assert.Contains(activities, static a => string.Equals(a.OperationName, "kern.auth.token_create", StringComparison.Ordinal));
        Assert.Contains(activities, static a => string.Equals(a.OperationName, "kern.auth.token_revoke", StringComparison.Ordinal));

        foreach (Activity activity in activities)
        {
            foreach (KeyValuePair<string, string?> tag in activity.Tags)
            {
                string value = tag.Value ?? string.Empty;
                Assert.DoesNotContain(issued.PlaintextToken, value, StringComparison.Ordinal);
                Assert.DoesNotContain(secretUserId, value, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task CliCommands_AuthTokensAndAuthTokenRevoke_ManageTokensWithoutLeakingSecrets()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        Kern.Auth.Stores.InMemoryApiTokenStore store = new(timeProvider);
        KernApiTokenManager tokenManager = new(store, timeProvider);

        // Empty list.
        (int emptyExit, string emptyOutput) = await RunCommandAsync(_tokensArgs, timeProvider, store, ct);
        Assert.Equal(0, emptyExit);
        Assert.Contains("No active API tokens found.", emptyOutput, StringComparison.Ordinal);

        IssuedApiToken alice1 = await tokenManager.CreateTokenAsync("alice", "CLI Token 1", ["tasks:read"], TimeSpan.FromDays(7), ct);
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        IssuedApiToken alice2 = await tokenManager.CreateTokenAsync("alice", "CLI Token 2", ["tasks:write"], null, ct);
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        IssuedApiToken bob1 = await tokenManager.CreateTokenAsync("bob", "Bob Token", ["*"], null, ct);

        // List all tokens without ever outputting plaintext secrets.
        (int listExit, string listOutput) = await RunCommandAsync(_tokensArgs, timeProvider, store, ct);
        Assert.Equal(0, listExit);
        Assert.Contains(alice1.Token.TokenId.ToString("D", CultureInfo.InvariantCulture), listOutput, StringComparison.Ordinal);
        Assert.Contains("CLI Token 1", listOutput, StringComparison.Ordinal);
        Assert.Contains("tasks:read", listOutput, StringComparison.Ordinal);
        Assert.DoesNotContain(alice1.PlaintextToken, listOutput, StringComparison.Ordinal);
        Assert.DoesNotContain(alice2.PlaintextToken, listOutput, StringComparison.Ordinal);
        Assert.DoesNotContain(bob1.PlaintextToken, listOutput, StringComparison.Ordinal);

        // Filter by --user and --limit (both space and equals forms).
        (int filterExit, string filterOutput) = await RunCommandAsync(_tokensFilterArgs, timeProvider, store, ct);
        Assert.Equal(0, filterExit);
        Assert.Contains(alice2.Token.TokenId.ToString("D", CultureInfo.InvariantCulture), filterOutput, StringComparison.Ordinal);
        Assert.DoesNotContain(bob1.Token.TokenId.ToString("D", CultureInfo.InvariantCulture), filterOutput, StringComparison.Ordinal);

        (int equalsExit, string equalsOutput) = await RunCommandAsync(_tokensEqualsArgs, timeProvider, store, ct);
        Assert.Equal(0, equalsExit);
        Assert.Contains(alice1.Token.TokenId.ToString("D", CultureInfo.InvariantCulture), equalsOutput, StringComparison.Ordinal);
        Assert.Contains(alice2.Token.TokenId.ToString("D", CultureInfo.InvariantCulture), equalsOutput, StringComparison.Ordinal);

        // Revoke single token by ID.
        string alice1Id = alice1.Token.TokenId.ToString("D", CultureInfo.InvariantCulture);
        (int revokeOneExit, string revokeOneOutput) = await RunCommandAsync(["auth:token-revoke", alice1Id], timeProvider, store, ct);
        Assert.Equal(0, revokeOneExit);
        Assert.Contains($"Revoked API token '{alice1Id}'.", revokeOneOutput, StringComparison.Ordinal);
        Assert.Null(await tokenManager.AuthenticateAsync(alice1.PlaintextToken, ct));

        // Re-revoking returns exit code 1.
        (int revokeAgainExit, _) = await RunCommandAsync(["auth:token-revoke", alice1Id], timeProvider, store, ct);
        Assert.Equal(1, revokeAgainExit);

        // Revoke all for user.
        (int revokeUserExit, string revokeUserOutput) = await RunCommandAsync(_revokeBobArgs, timeProvider, store, ct);
        Assert.Equal(0, revokeUserExit);
        Assert.Contains("Revoked 1 active API token for user 'bob'.", revokeUserOutput, StringComparison.Ordinal);
        Assert.Null(await tokenManager.AuthenticateAsync(bob1.PlaintextToken, ct));

        // Invalid CLI arguments fail with exit code 1 (Rule 11).
        (int badOptionExit, _) = await RunCommandAsync(["auth:tokens", "--unknown"], timeProvider, store, ct);
        Assert.Equal(1, badOptionExit);

        (int badLimitExit, _) = await RunCommandAsync(["auth:tokens", "--limit", "0"], timeProvider, store, ct);
        Assert.Equal(1, badLimitExit);

        (int badRevokeExit, _) = await RunCommandAsync(["auth:token-revoke", "not-a-guid"], timeProvider, store, ct);
        Assert.Equal(1, badRevokeExit);

        (int bothTargetsExit, _) = await RunCommandAsync(["auth:token-revoke", alice1Id, "--user", "alice"], timeProvider, store, ct);
        Assert.Equal(1, bothTargetsExit);
    }

    [Fact]
    public async Task Playground_ApiTokenLifecycleEnforcesScopesRevocationAndValidation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

        // Sign in with cookie session first.
        string demoPassword = Environment.GetEnvironmentVariable("KERN_PLAYGROUND_DEMO_PASSWORD") ?? "kern-demo-pass";
        using HttpResponseMessage loginResponse = await client.PostAsJsonAsync(
            new Uri("/api/auth/login", UriKind.Relative),
            new { email = "demo@kern.dev", password = demoPassword },
            ct);
        Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
        string cookieHeader = ExtractCookiePair(loginResponse);

        // Bad input: unknown field rejected with 400.
        using (HttpRequestMessage badReq = new(HttpMethod.Post, new Uri("/api/auth/tokens", UriKind.Relative)))
        {
            badReq.Headers.Add("Cookie", cookieHeader);
            badReq.Content = new StringContent("""{"name":"CI","extra":true}""", Encoding.UTF8, "application/json");
            using HttpResponseMessage badResp = await client.SendAsync(badReq, ct);
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
        }

        // Create a scoped token via cookie session.
        string tokenId;
        string plaintextToken;
        using (HttpRequestMessage createReq = new(HttpMethod.Post, new Uri("/api/auth/tokens", UriKind.Relative)))
        {
            createReq.Headers.Add("Cookie", cookieHeader);
            createReq.Content = JsonContent.Create(new { name = "CI Reader", scopes = _tasksReadScope, expiresInDays = 7 });
            using HttpResponseMessage createResp = await client.SendAsync(createReq, ct);
            Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);

            using JsonDocument doc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync(ct));
            tokenId = doc.RootElement.GetProperty("token").GetProperty("tokenId").GetString()!;
            plaintextToken = doc.RootElement.GetProperty("plaintextToken").GetString()!;
            Assert.StartsWith(KernAuthDefaults.ApiTokenPrefix, plaintextToken, StringComparison.Ordinal);
        }

        // Listing active tokens never returns plaintextToken.
        using (HttpRequestMessage listReq = new(HttpMethod.Get, new Uri("/api/auth/tokens", UriKind.Relative)))
        {
            listReq.Headers.Add("Cookie", cookieHeader);
            using HttpResponseMessage listResp = await client.SendAsync(listReq, ct);
            Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
            string listJson = await listResp.Content.ReadAsStringAsync(ct);
            Assert.Contains(tokenId, listJson, StringComparison.Ordinal);
            Assert.DoesNotContain(plaintextToken, listJson, StringComparison.Ordinal);
        }

        // Bearer token with tasks:read accesses /api/tokens/verify (200) but is forbidden on /api/auth/tokens POST (403).
        using (HttpRequestMessage verifyReq = new(HttpMethod.Get, new Uri("/api/tokens/verify", UriKind.Relative)))
        {
            verifyReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", plaintextToken);
            using HttpResponseMessage verifyResp = await client.SendAsync(verifyReq, ct);
            Assert.Equal(HttpStatusCode.OK, verifyResp.StatusCode);
            string verifyJson = await verifyResp.Content.ReadAsStringAsync(ct);
            Assert.Contains("demo-user", verifyJson, StringComparison.Ordinal);
            Assert.Contains(tokenId, verifyJson, StringComparison.Ordinal);
        }

        using (HttpRequestMessage forbiddenReq = new(HttpMethod.Post, new Uri("/api/auth/tokens", UriKind.Relative)))
        {
            forbiddenReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", plaintextToken);
            forbiddenReq.Content = JsonContent.Create(new { name = "Escalation" });
            using HttpResponseMessage forbiddenResp = await client.SendAsync(forbiddenReq, ct);
            Assert.Equal(HttpStatusCode.Forbidden, forbiddenResp.StatusCode);
        }

        // Revoke token via cookie session -> Bearer token immediately returns 401.
        using (HttpRequestMessage deleteReq = new(HttpMethod.Delete, new Uri($"/api/auth/tokens/{tokenId}", UriKind.Relative)))
        {
            deleteReq.Headers.Add("Cookie", cookieHeader);
            using HttpResponseMessage deleteResp = await client.SendAsync(deleteReq, ct);
            Assert.Equal(HttpStatusCode.OK, deleteResp.StatusCode);
        }

        using (HttpRequestMessage revokedReq = new(HttpMethod.Get, new Uri("/api/tokens/verify", UriKind.Relative)))
        {
            revokedReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", plaintextToken);
            using HttpResponseMessage revokedResp = await client.SendAsync(revokedReq, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, revokedResp.StatusCode);
        }
    }

    private static async Task<WebApplication> StartTokenTestAppAsync(
        string? postgresConnectionString,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(timeProvider);
        builder.Services.AddKernAuth(auth =>
        {
            auth.PostgresConnectionString = postgresConnectionString;
            auth.ApplicationName = "TokenTestApp";
        });

        WebApplication app = builder.Build();
        app.UseKernAuth();

        app.MapPost("/test-login", static async (HttpContext ctx, IKernSessionManager sessions, CancellationToken ct) =>
        {
            ClaimsIdentity identity = new([new Claim(ClaimTypes.NameIdentifier, "cookie-user")], KernAuthDefaults.AuthenticationScheme);
            _ = await sessions.SignInAsync(ctx, new ClaimsPrincipal(identity), cancellationToken: ct);
            return Results.Ok();
        });

        app.MapGet("/api/read", static (ClaimsPrincipal user) =>
            Results.Ok(new { userId = user.FindFirstValue(ClaimTypes.NameIdentifier) }))
            .RequireAuthorization(static policy => policy.RequireScope("tasks:read"));

        app.MapPost("/api/write", static (ClaimsPrincipal user) =>
            Results.Ok(new { userId = user.FindFirstValue(ClaimTypes.NameIdentifier) }))
            .RequireAuthorization(static policy => policy.RequireScope("tasks:write"));

        app.MapPost("/api/token-only-write", static (ClaimsPrincipal user) =>
            Results.Ok(new { userId = user.FindFirstValue(ClaimTypes.NameIdentifier) }))
            .RequireAuthorization(static policy => policy.RequireApiTokenScope("tasks:write"));

        await app.StartAsync(cancellationToken);
        return app;
    }

    private static async Task<(int ExitCode, string Output)> RunCommandAsync(
        string[] args,
        TimeProvider timeProvider,
        IApiTokenStore store,
        CancellationToken cancellationToken)
    {
        using TestConsole console = new();
        console.Width(200);
        KernOptions options = new()
        {
            AppName = "Kern API Token CLI Tests",
            HealthPath = "/up",
            EnableStaticAssets = false,
            Console = console,
            ConfigureServices = services =>
            {
                services.AddSingleton(timeProvider);
                services.AddKernAuth(static _ => { });
                services.AddSingleton(store);
            },
        };
        options.AddKernAuthCommands();

        int exitCode = await KernApp.RunAsync(args, options, cancellationToken);
        return (exitCode, console.Output);
    }

    private static string ExtractCookiePair(HttpResponseMessage response)
    {
        string setCookie = response.Headers.GetValues("Set-Cookie")
            .First(static header => header.StartsWith($"{KernAuthDefaults.DefaultCookieName}=", StringComparison.Ordinal));
        int semicolon = setCookie.IndexOf(';', StringComparison.Ordinal);
        return semicolon > 0 ? setCookie[..semicolon] : setCookie;
    }

    private static string GetAdminConnectionString() =>
        Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL") ?? _defaultPostgresConnectionString;
}
