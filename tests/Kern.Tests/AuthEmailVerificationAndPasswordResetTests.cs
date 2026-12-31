using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Kern.Auth;
using Kern.Auth.Stores;
using Kern.Core;
using Kern.Core.Diagnostics;
using Kern.Data.Testing;
using Kern.Jobs.Worker;
using Kern.Mail;
using Kern.Mail.Transports;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Kern.Realtime;
using Kern.Realtime.Hubs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console.Testing;

namespace Kern.Tests;

public sealed class AuthEmailVerificationAndPasswordResetTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly Uri _hubUri = new("http://localhost/_kern/realtime");
    private static readonly TimeSpan _revokeTimeout = TimeSpan.FromSeconds(10);
    private static readonly string[] _pruneArgs = ["auth:prune"];

    [Fact]
    public void IssuedAuthToken_ToString_RedactsPlaintextToken()
    {
        AuthTokenRecord record = new(
            Guid.CreateVersion7(),
            "user-1",
            AuthTokenPurposes.PasswordReset,
            _fixedNow,
            _fixedNow.AddHours(1),
            ConsumedAt: null);
        const string secret = "kern_pr_0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        IssuedAuthToken issued = new(record, secret);
        string formatted = issued.ToString();

        Assert.DoesNotContain(secret, formatted, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", formatted, StringComparison.Ordinal);
    }

    [Fact]
    public void Validator_ReportsNonPositiveTokenLifetimesAlongsideOtherErrors()
    {
        KernAuthOptions options = new()
        {
            EmailVerificationTokenLifetime = TimeSpan.Zero,
            PasswordResetTokenLifetime = TimeSpan.FromSeconds(-5),
        };

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernAuthValidator.Validate(options));
        Assert.Contains(ex.Errors, static e => e.Contains("EmailVerificationTokenLifetime", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("PasswordResetTokenLifetime", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TokenManager_EnforcesSingleUseExpiryCrossPurposeReissueAndRedactedDiagnostics()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);

        string authSourceName = KernDiagnostics.AuthSource.Name;
        ConcurrentQueue<Activity> activities = new();
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => string.Equals(source.Name, authSourceName, StringComparison.Ordinal),
            Sample = static (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Enqueue,
        };
        ActivitySource.AddActivityListener(listener);

        ServiceCollection services = new();
        services.AddSingleton<TimeProvider>(clock);
        services.AddKernAuth(static auth =>
        {
            auth.EmailVerificationTokenLifetime = TimeSpan.FromHours(12);
            auth.PasswordResetTokenLifetime = TimeSpan.FromMinutes(30);
        });

        await using ServiceProvider provider = services.BuildServiceProvider();
        IKernAuthTokenManager manager = provider.GetRequiredService<IKernAuthTokenManager>();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            manager.IssueEmailVerificationTokenAsync("alice", TimeSpan.Zero, ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            manager.IssuePasswordResetTokenAsync("alice", TimeSpan.FromMinutes(-1), ct));

        // Reissuing invalidates older active token for the same user + purpose.
        IssuedAuthToken oldVerify = await manager.IssueEmailVerificationTokenAsync("alice", cancellationToken: ct);
        IssuedAuthToken newVerify = await manager.IssueEmailVerificationTokenAsync("alice", cancellationToken: ct);

        Assert.False((await manager.ConsumeEmailVerificationTokenAsync(oldVerify.PlaintextToken, ct)).Succeeded);

        // Cross-purpose confusion rejected.
        Assert.False((await manager.CompletePasswordResetAsync(
            newVerify.PlaintextToken,
            static (_, _) => Task.CompletedTask,
            ct)).Succeeded);

        // Blank, malformed, and oversized tokens rejected without throwing.
        string[] badTokens = ["", "   ", "not-a-token", $"{KernAuthDefaults.EmailVerifyTokenPrefix}{new string('a', 512)}"];
        foreach (string badToken in badTokens)
        {
            AuthTokenConsumeResult verifyBad = await manager.ConsumeEmailVerificationTokenAsync(badToken, ct);
            AuthTokenConsumeResult resetBad = await manager.CompletePasswordResetAsync(
                badToken,
                static (_, _) => Task.CompletedTask,
                ct);
            Assert.False(verifyBad.Succeeded);
            Assert.False(resetBad.Succeeded);
            Assert.Equal("Invalid or expired token.", verifyBad.FailureReason);
            Assert.Equal("Invalid or expired token.", resetBad.FailureReason);
        }

        // Valid consumption succeeds once, replay fails.
        AuthTokenConsumeResult verifyOk = await manager.ConsumeEmailVerificationTokenAsync(newVerify.PlaintextToken, ct);
        Assert.True(verifyOk.Succeeded);
        Assert.Equal("alice", verifyOk.UserId);
        Assert.False((await manager.ConsumeEmailVerificationTokenAsync(newVerify.PlaintextToken, ct)).Succeeded);

        // Expiry check for password reset.
        IssuedAuthToken expiringReset = await manager.IssuePasswordResetTokenAsync("alice", cancellationToken: ct);
        clock.Advance(TimeSpan.FromMinutes(30));
        bool callbackInvoked = false;
        AuthTokenConsumeResult expiredResult = await manager.CompletePasswordResetAsync(
            expiringReset.PlaintextToken,
            (_, _) =>
            {
                callbackInvoked = true;
                return Task.CompletedTask;
            },
            ct);
        Assert.False(expiredResult.Succeeded);
        Assert.False(callbackInvoked);

        // Ensure zero secrets, hashes, or userIds leaked to traces/tags (Rule 14).
        static string HashHex(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

        string[] forbiddenValues =
        [
            oldVerify.PlaintextToken,
            newVerify.PlaintextToken,
            expiringReset.PlaintextToken,
            HashHex(oldVerify.PlaintextToken),
            HashHex(newVerify.PlaintextToken),
            HashHex(expiringReset.PlaintextToken),
            "alice",
        ];

        Assert.NotEmpty(activities);
        foreach (Activity activity in activities)
        {
            foreach (KeyValuePair<string, string?> tag in activity.TagObjects.Select(static kvp =>
                new KeyValuePair<string, string?>(kvp.Key, kvp.Value?.ToString())))
            {
                string combined = $"{activity.OperationName}|{tag.Key}={tag.Value}";
                foreach (string secret in forbiddenValues)
                {
                    Assert.DoesNotContain(secret, combined, StringComparison.Ordinal);
                }
            }
        }
    }

    [Fact]
    public async Task PruneCommand_RemovesExpiredAndConsumedAuthTokens()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(_fixedNow);
        InMemoryAuthTokenStore authTokenStore = new(clock);

        _ = await authTokenStore.CreateAsync(Guid.CreateVersion7(), "hash-keep", "alice", AuthTokenPurposes.EmailVerify, _fixedNow.AddHours(2), ct);
        _ = await authTokenStore.CreateAsync(Guid.CreateVersion7(), "hash-consumed", "alice", AuthTokenPurposes.PasswordReset, _fixedNow.AddHours(2), ct);
        _ = await authTokenStore.CreateAsync(Guid.CreateVersion7(), "hash-expired", "bob", AuthTokenPurposes.PasswordReset, _fixedNow.AddMinutes(5), ct);
        Assert.NotNull(await authTokenStore.ConsumeByHashAsync("hash-consumed", AuthTokenPurposes.PasswordReset, ct));
        clock.Advance(TimeSpan.FromMinutes(10));

        using TestConsole console = new();
        console.Width(200);
        KernOptions options = new()
        {
            AppName = "Auth Prune Token Test",
            HealthPath = "/up",
            EnableStaticAssets = false,
            Console = console,
            ConfigureServices = services =>
            {
                services.AddSingleton<TimeProvider>(clock);
                services.AddKernAuth();
                services.AddSingleton<IAuthTokenStore>(authTokenStore);
            },
        };
        options.AddKernAuthCommands();

        int exitCode = await KernApp.RunAsync(_pruneArgs, options, ct);
        Assert.Equal(0, exitCode);
        Assert.Contains("Pruned 2 expired or consumed auth tokens.", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MultiNodePostgres_PasswordResetOnNode1_UpdatesPasswordAndRevokesSessionsAndSignalROnNode2()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: ct);

        string postgresChannel = $"kern_rt_pwreset_{Guid.NewGuid():N}"[..24];
        await using WebApplication node1 = await StartMultiNodeAppAsync(database.ConnectionString, postgresChannel, ct);
        await using WebApplication node2 = await StartMultiNodeAppAsync(database.ConnectionString, postgresChannel, ct);

        await using IAsyncDisposable readySubscription = await node2.Services
            .GetRequiredService<IRealtimeBackplane>()
            .SubscribeAsync(static (_, _) => ValueTask.CompletedTask, ct);

        HttpClient node1Client = node1.GetTestServer().CreateClient();
        HttpClient node2Client = node2.GetTestServer().CreateClient();

        string aliceCookie = await SignInAsync(node1Client, "alice", ct);
        string bobCookie = await SignInAsync(node1Client, "bob", ct);

        await using HubConnection aliceConnection = CreateHubConnection(node2, aliceCookie);
        TaskCompletionSource aliceClosedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        aliceConnection.Closed += _ =>
        {
            aliceClosedTcs.TrySetResult();
            return Task.CompletedTask;
        };

        await using HubConnection bobConnection = CreateHubConnection(node2, bobCookie);
        await aliceConnection.StartAsync(ct);
        await aliceConnection.InvokeAsync("Subscribe", "users:alice", ct);
        await bobConnection.StartAsync(ct);
        await bobConnection.InvokeAsync("Subscribe", "users:bob", ct);

        IKernAuthTokenManager node1Tokens = node1.Services.GetRequiredService<IKernAuthTokenManager>();
        IssuedAuthToken resetToken = await node1Tokens.IssuePasswordResetTokenAsync("alice", cancellationToken: ct);

        string? updatedUserId = null;
        int updateCalls = 0;
        Task<AuthTokenConsumeResult>[] races = [.. Enumerable
            .Range(0, 4)
            .Select(_ => node1Tokens.CompletePasswordResetAsync(
                resetToken.PlaintextToken,
                (userId, _) =>
                {
                    Interlocked.Increment(ref updateCalls);
                    updatedUserId = userId;
                    return Task.CompletedTask;
                },
                ct))];

        AuthTokenConsumeResult[] results = await Task.WhenAll(races);
        Assert.Single(results, static r => r.Succeeded);
        Assert.Equal(1, updateCalls);
        Assert.Equal("alice", updatedUserId);

        await aliceClosedTcs.Task.WaitAsync(_revokeTimeout, ct);

        Assert.Equal(HttpStatusCode.Unauthorized, await GetStatusAsync(node1Client, "/api/me", aliceCookie, ct));
        Assert.Equal(HttpStatusCode.Unauthorized, await GetStatusAsync(node2Client, "/api/me", aliceCookie, ct));
        Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(node1Client, "/api/me", bobCookie, ct));
        Assert.Equal(HttpStatusCode.OK, await GetStatusAsync(node2Client, "/api/me", bobCookie, ct));

        await bobConnection.StopAsync(ct);
        await node2.StopAsync(ct);
        await node1.StopAsync(ct);
    }

    [Fact]
    public async Task Playground_EmailVerificationAndPasswordResetFlows_EnforceSecurityAndRedaction()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

        // 1. Verification notification requires authentication.
        using (HttpResponseMessage unauthNotify = await client.PostAsync(
            new Uri("/api/auth/email/verification-notification", UriKind.Relative),
            content: null,
            ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauthNotify.StatusCode);
        }

        // 2. Forgot password returns identical 202 Accepted shape for known and unknown email,
        // and never reflects an untrusted Host header into the queued reset email.
        using HttpRequestMessage knownForgotReq = new(HttpMethod.Post, new Uri("/api/auth/password/forgot", UriKind.Relative))
        {
            Content = JsonContent.Create(new { email = PlaygroundUserStore.DemoEmail }),
        };
        knownForgotReq.Headers.Host = "evil.example";
        using HttpResponseMessage knownForgot = await client.SendAsync(knownForgotReq, ct);

        using HttpResponseMessage unknownForgot = await client.PostAsJsonAsync(
            new Uri("/api/auth/password/forgot", UriKind.Relative),
            new { email = "nobody@example.com" },
            ct);

        string knownBody = await knownForgot.Content.ReadAsStringAsync(ct);
        string unknownBody = await unknownForgot.Content.ReadAsStringAsync(ct);

        Assert.Equal(HttpStatusCode.Accepted, knownForgot.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, unknownForgot.StatusCode);
        Assert.Equal(unknownBody, knownBody);
        Assert.DoesNotContain(KernAuthDefaults.PasswordResetTokenPrefix, knownBody, StringComparison.Ordinal);

        KernQueueWorker worker = factory.Services.GetRequiredService<KernQueueWorker>();
        _ = await DrainQueueAsync(worker, ct);

        InMemoryMailTransport mailTransport = factory.Services.GetRequiredService<InMemoryMailTransport>();
        KernMailMessage? resetMail = mailTransport.SentMessages.FirstOrDefault(
            static m => string.Equals(m.Subject, "Reset your password", StringComparison.Ordinal));
        Assert.NotNull(resetMail);
        Assert.Contains(resetMail.To, static addr => string.Equals(addr.Address, PlaygroundUserStore.DemoEmail, StringComparison.Ordinal));
        Assert.Contains("https://kern.playground.local/reset-password?token=", resetMail.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("evil.example", resetMail.HtmlBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("evil.example", resetMail.TextBody ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // 3. Bad JSON payloads (unknown fields, blank token, oversized token, short password) are rejected.
        string[] badVerifyPayloads =
        [
            "{}",
            """{"token":""}""",
            """{"token":"abc","extra":true}""",
            $$"""{"token":"{{new string('x', 300)}}"}""",
        ];
        foreach (string payload in badVerifyPayloads)
        {
            using StringContent content = new(payload, Encoding.UTF8, "application/json");
            using HttpResponseMessage bad = await client.PostAsync(new Uri("/api/auth/email/verify", UriKind.Relative), content, ct);
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        }

        string[] badResetPayloads =
        [
            "{}",
            """{"token":"abc","newPassword":"short"}""",
            """{"token":"abc","newPassword":"valid-password-1","extra":1}""",
        ];
        foreach (string payload in badResetPayloads)
        {
            using StringContent content = new(payload, Encoding.UTF8, "application/json");
            using HttpResponseMessage bad = await client.PostAsync(new Uri("/api/auth/password/reset", UriKind.Relative), content, ct);
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        }

        // 4. Sign in, request verification email, consume valid token, replay fails.
        string seedPassword = GetDemoPassword();
        (string cookieHeader, _) = await LoginPlaygroundAsync(client, PlaygroundUserStore.DemoEmail, seedPassword, ct);

        using (HttpRequestMessage notifyReq = new(HttpMethod.Post, new Uri("/api/auth/email/verification-notification", UriKind.Relative)))
        {
            notifyReq.Headers.Add("Cookie", cookieHeader);
            using HttpResponseMessage notifyResp = await client.SendAsync(notifyReq, ct);
            Assert.Equal(HttpStatusCode.Accepted, notifyResp.StatusCode);
            string notifyBody = await notifyResp.Content.ReadAsStringAsync(ct);
            Assert.DoesNotContain(KernAuthDefaults.EmailVerifyTokenPrefix, notifyBody, StringComparison.Ordinal);
        }

        _ = await DrainQueueAsync(worker, ct);
        KernMailMessage? verifyMail = mailTransport.SentMessages.FirstOrDefault(
            static m => string.Equals(m.Subject, "Verify your email address", StringComparison.Ordinal));
        Assert.NotNull(verifyMail);
        Assert.Contains("https://kern.playground.local/verify-email?token=", verifyMail.HtmlBody, StringComparison.Ordinal);

        IKernAuthTokenManager tokens = factory.Services.GetRequiredService<IKernAuthTokenManager>();
        IssuedAuthToken verifyIssued = await tokens.IssueEmailVerificationTokenAsync("demo-user", cancellationToken: ct);

        using (HttpResponseMessage verifyOk = await client.PostAsJsonAsync(
            new Uri("/api/auth/email/verify", UriKind.Relative),
            new { token = verifyIssued.PlaintextToken },
            ct))
        {
            Assert.Equal(HttpStatusCode.OK, verifyOk.StatusCode);
        }

        IPlaygroundUserStore userStore = factory.Services.GetRequiredService<IPlaygroundUserStore>();
        PlaygroundUserRecord? verifiedUser = await userStore.FindByIdAsync("demo-user", ct);
        Assert.NotNull(verifiedUser?.EmailVerifiedAt);

        using (HttpResponseMessage verifyReplay = await client.PostAsJsonAsync(
            new Uri("/api/auth/email/verify", UriKind.Relative),
            new { token = verifyIssued.PlaintextToken },
            ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, verifyReplay.StatusCode);
        }

        // 5. Password reset revokes existing session cookie and switches credentials.
        IssuedAuthToken resetIssued = await tokens.IssuePasswordResetTokenAsync("demo-user", cancellationToken: ct);
        const string updatedPassword = "updated-strong-password-42";

        using (HttpResponseMessage resetOk = await client.PostAsJsonAsync(
            new Uri("/api/auth/password/reset", UriKind.Relative),
            new { token = resetIssued.PlaintextToken, newPassword = updatedPassword },
            ct))
        {
            Assert.Equal(HttpStatusCode.OK, resetOk.StatusCode);
        }

        using (HttpRequestMessage meReq = new(HttpMethod.Get, new Uri("/api/auth/me", UriKind.Relative)))
        {
            meReq.Headers.Add("Cookie", cookieHeader);
            using HttpResponseMessage meResp = await client.SendAsync(meReq, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, meResp.StatusCode);
        }

        using (HttpResponseMessage oldLogin = await client.PostAsJsonAsync(
            new Uri("/api/auth/login", UriKind.Relative),
            new { email = PlaygroundUserStore.DemoEmail, password = seedPassword },
            ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, oldLogin.StatusCode);
        }

        _ = await LoginPlaygroundAsync(client, PlaygroundUserStore.DemoEmail, updatedPassword, ct);
    }

    [Fact]
    public async Task Playground_ForgotPassword_EnforcesRateLimiting()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using WebApplicationFactory<Program> factory = new();
        using HttpClient client = factory.CreateClient();

        bool hitRateLimit = false;
        for (int i = 0; i < 25; i++)
        {
            using HttpResponseMessage response = await client.PostAsJsonAsync(
                new Uri("/api/auth/password/forgot", UriKind.Relative),
                new { email = "rate-limit@example.com" },
                ct);

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                hitRateLimit = true;
                break;
            }

            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }

        Assert.True(hitRateLimit, "Expected POST /api/auth/password/forgot to enforce auth-password-reset rate limit.");
    }

    private static async Task<WebApplication> StartMultiNodeAppAsync(
        string connectionString,
        string postgresChannel,
        CancellationToken cancellationToken)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();

        builder.Services.AddKernAuth(options =>
        {
            options.PostgresConnectionString = connectionString;
            options.ApplicationName = "PasswordResetRevokeTest";
        });

        builder.Services.AddKernRealtime(options =>
        {
            options.PostgresConnectionString = connectionString;
            options.PostgresChannel = postgresChannel;
            options.AddChannel(
                "users:{userId}",
                authorizeAsync: static (ctx, _) => ValueTask.FromResult(
                    string.Equals(
                        ctx.User.FindFirstValue(ClaimTypes.NameIdentifier),
                        ctx.Parameters["userId"],
                        StringComparison.Ordinal)));
        });

        WebApplication app = builder.Build();
        app.UseKernAuth();
        app.MapKernRealtime();

        app.MapPost("/signin/{userId}", async (string userId, HttpContext httpContext, IKernSessionManager sessions) =>
        {
            ClaimsIdentity identity = new([new Claim(ClaimTypes.NameIdentifier, userId)], KernAuthDefaults.AuthenticationScheme);
            Guid sessionId = await sessions.SignInAsync(httpContext, new ClaimsPrincipal(identity), cancellationToken: httpContext.RequestAborted);
            return Results.Ok(new { sessionId });
        });

        app.MapGet("/api/me", static (HttpContext httpContext) =>
                Results.Ok(new { user = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier) }))
            .RequireAuthorization();

        await app.StartAsync(cancellationToken);
        return app;
    }

    private static async Task<string> SignInAsync(HttpClient client, string userId, CancellationToken ct)
    {
        using HttpResponseMessage response = await client.PostAsync(new Uri($"/signin/{userId}", UriKind.Relative), null, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string setCookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        return setCookie.Split(';', 2)[0];
    }

    private static async Task<(string CookieHeader, Guid SessionId)> LoginPlaygroundAsync(
        HttpClient client,
        string email,
        string password,
        CancellationToken ct)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync(
            new Uri("/api/auth/login", UriKind.Relative),
            new { email, password },
            ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string setCookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return (setCookie.Split(';', 2)[0], doc.RootElement.GetProperty("sessionId").GetGuid());
    }

    private static async Task<HttpStatusCode> GetStatusAsync(HttpClient client, string path, string cookieHeader, CancellationToken ct)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Add("Cookie", cookieHeader);
        using HttpResponseMessage response = await client.SendAsync(request, ct);
        return response.StatusCode;
    }

    private static HubConnection CreateHubConnection(WebApplication app, string cookieHeader) =>
        new HubConnectionBuilder()
            .WithUrl(_hubUri, options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => app.GetTestServer().CreateHandler();
                options.Headers.Add("Cookie", cookieHeader);
            })
            .Build();

    private static string GetDemoPassword()
    {
        string? configured = Environment.GetEnvironmentVariable("PLAYGROUND_DEMO_PASSWORD");
        return string.IsNullOrWhiteSpace(configured) ? "kern-demo-pass" : configured;
    }

    private static async Task<int> DrainQueueAsync(KernQueueWorker worker, CancellationToken ct)
    {
        int processed = 0;
        while (true)
        {
            int count = await worker.ProcessOnceAsync(cancellationToken: ct);
            if (count == 0)
            {
                return processed;
            }

            processed += count;
        }
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }
}
