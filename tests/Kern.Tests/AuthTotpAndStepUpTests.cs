using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using Kern.Auth;
using Kern.Auth.Stores;
using Kern.Core;
using Kern.Core.Diagnostics;
using Kern.Data.Testing;
using Kern.RateLimiting;
using Kern.Realtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Kern.Tests;

public sealed class AuthTotpAndStepUpTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    // Official RFC 6238 Appendix B SHA-1 test seed ("12345678901234567890").
    private static readonly byte[] _rfc6238Seed = "12345678901234567890"u8.ToArray();

    [Theory]
    [InlineData(59L, "287082")]
    [InlineData(1111111109L, "081804")]
    [InlineData(1111111111L, "050471")]
    [InlineData(1234567890L, "005924")]
    [InlineData(2000000000L, "279037")]
    [InlineData(20000000000L, "353130")]
    public void TotpCrypto_MatchesRfc6238Sha1Vectors(long unixSeconds, string expectedSixDigit)
    {
        long step = TotpCrypto.GetTimeStep(DateTimeOffset.FromUnixTimeSeconds(unixSeconds));
        string actual = TotpCrypto.ComputeCode(_rfc6238Seed, step, digits: 6);
        Assert.Equal(expectedSixDigit, actual);
    }

    [Fact]
    public void TotpCrypto_Base32ProvisioningUriAndRedaction()
    {
        string encoded = TotpCrypto.EncodeBase32(_rfc6238Seed);
        Assert.Equal("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", encoded);
        Assert.Equal(_rfc6238Seed, TotpCrypto.DecodeBase32(encoded));

        Uri uri = TotpCrypto.BuildProvisioningUri("Kern App", "user@example.com", _rfc6238Seed);
        Assert.Equal("otpauth", uri.Scheme);
        Assert.Equal("totp", uri.Host);
        Assert.Contains("secret=GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", uri.Query, StringComparison.Ordinal);
        Assert.Contains("issuer=Kern%20App", uri.Query, StringComparison.Ordinal);
        Assert.Contains("algorithm=SHA1", uri.Query, StringComparison.Ordinal);
        Assert.Contains("digits=6", uri.Query, StringComparison.Ordinal);
        Assert.Contains("period=30", uri.Query, StringComparison.Ordinal);

        // Rule 14: secret, URI, and recovery codes must never appear in ToString().
        TotpEnrollmentStart start = new(encoded, uri);
        Assert.DoesNotContain(encoded, start.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("otpauth://", start.ToString(), StringComparison.Ordinal);

        TotpConfirmResult confirm = TotpConfirmResult.Success(["ABCD-EFGH-JKLM-NPQR"]);
        Assert.DoesNotContain("ABCD-EFGH-JKLM-NPQR", confirm.ToString(), StringComparison.Ordinal);

        TotpRecord record = new("user-secret-id", "cipher-blob-xyz", true, 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        Assert.DoesNotContain("cipher-blob-xyz", record.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("user-secret-id", record.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TotpManager_PreventsReplayInDriftWindowEncryptsAtRestAndRedactsTelemetry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string admin = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL") ?? _defaultPostgresConnectionString;
        await using KernPostgresTestDatabase db = await KernPostgresTestDatabase.CreateAsync(admin, cancellationToken: ct);

        FakeTimeProvider timeProvider = new(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));
        ConcurrentQueue<string> observedTags = new();

        using ActivityListener activityListener = new()
        {
            ShouldListenTo = static source => string.Equals(source.Name, KernDiagnostics.AuthName, StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                foreach (KeyValuePair<string, object?> tag in activity.TagObjects)
                {
                    observedTags.Enqueue($"{tag.Key}={tag.Value}");
                }
            },
        };
        ActivitySource.AddActivityListener(activityListener);

        using MeterListener meterListener = new();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (string.Equals(instrument.Meter.Name, KernDiagnostics.AuthName, StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                observedTags.Enqueue($"{tag.Key}={tag.Value}");
            }
        });
        meterListener.Start();

        ServiceCollection services = new();
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddLogging();
        services.AddKernAuth(auth =>
        {
            auth.PostgresConnectionString = db.ConnectionString;
            auth.TotpIssuer = "Kern Test";
            auth.TotpAllowedDriftSteps = 1;
            auth.RecoveryCodeCount = 4;
        });
        services.AddSingleton<ITwoFactorStore>(new PostgresTwoFactorStore(db.ConnectionString, timeProvider, useClientClock: true));

        await using ServiceProvider sp = services.BuildServiceProvider();
        IKernTwoFactorManager manager = sp.GetRequiredService<IKernTwoFactorManager>();
        ITwoFactorStore store = sp.GetRequiredService<ITwoFactorStore>();

        TotpEnrollmentStart enrollment = await manager.BeginTotpEnrollmentAsync("alice", "alice@example.com", ct);
        byte[] secretBytes = TotpCrypto.DecodeBase32(enrollment.SharedSecretBase32);

        // Secret MUST be encrypted at rest in PostgreSQL (never plaintext or Base32).
        await using (NpgsqlDataSource ds = NpgsqlDataSource.Create(db.ConnectionString))
        await using (NpgsqlConnection conn = await ds.OpenConnectionAsync(ct))
        await using (NpgsqlCommand cmd = new("SELECT protected_secret FROM kern_auth_totp WHERE user_id = 'alice';", conn))
        {
            string stored = (string)(await cmd.ExecuteScalarAsync(ct))!;
            Assert.DoesNotContain(enrollment.SharedSecretBase32, stored, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToBase64String(secretBytes), stored, StringComparison.Ordinal);
        }

        long enrollStep = TotpCrypto.GetTimeStep(timeProvider.GetUtcNow());
        string enrollCode = TotpCrypto.ComputeCode(secretBytes, enrollStep);
        TotpConfirmResult confirmed = await manager.ConfirmTotpEnrollmentAsync("alice", enrollCode, cancellationToken: ct);
        Assert.True(confirmed.Succeeded);
        Assert.Equal(4, confirmed.RecoveryCodes.Count);

        // Replay of the enrollment code in the SAME time step must fail.
        TwoFactorVerifyOutcome replaySame = await manager.VerifyTotpAsync("alice", enrollCode, ct);
        Assert.False(replaySame.Succeeded);

        // Advance into the next window and verify with the previous step's code (still in ±1 drift window).
        timeProvider.Advance(TimeSpan.FromSeconds(30));
        string nextCode = TotpCrypto.ComputeCode(secretBytes, enrollStep + 1);
        TwoFactorVerifyOutcome validNext = await manager.VerifyTotpAsync("alice", nextCode, ct);
        Assert.True(validNext.Succeeded);
        Assert.Equal("totp", validNext.Method);

        // Replaying that exact valid code even 30s later (±1 drift window) must be rejected!
        timeProvider.Advance(TimeSpan.FromSeconds(30));
        TwoFactorVerifyOutcome replayDrift = await manager.VerifyTotpAsync("alice", nextCode, ct);
        Assert.False(replayDrift.Succeeded);

        // Recovery code works once with lowercase/space normalization, then fails on replay.
        string recovery = confirmed.RecoveryCodes[0];
        string messyRecovery = string.Create(recovery.Length, recovery, static (span, input) =>
        {
            for (int i = 0; i < input.Length; i++)
            {
                char ch = input[i];
                span[i] = ch == '-' ? ' ' : (ch is >= 'A' and <= 'Z' ? (char)(ch + 32) : ch);
            }
        });
        TwoFactorVerifyOutcome recOk = await manager.VerifyRecoveryCodeAsync("alice", messyRecovery, ct);
        Assert.True(recOk.Succeeded);
        Assert.Equal("recovery", recOk.Method);

        TwoFactorVerifyOutcome recReplay = await manager.VerifyRecoveryCodeAsync("alice", recovery, ct);
        Assert.False(recReplay.Succeeded);

        // Verify stored recovery code row contains ONLY SHA-256 hash, never plaintext.
        await using (NpgsqlDataSource ds = NpgsqlDataSource.Create(db.ConnectionString))
        await using (NpgsqlConnection conn = await ds.OpenConnectionAsync(ct))
        await using (NpgsqlCommand cmd = new("SELECT code_hash FROM kern_auth_recovery_codes WHERE user_id = 'alice';", conn))
        await using (NpgsqlDataReader reader = await cmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                string storedHash = reader.GetString(0);
                Assert.Equal(64, storedHash.Length);
                foreach (string plain in confirmed.RecoveryCodes)
                {
                    Assert.DoesNotContain(plain, storedHash, StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        // Bad code formats rejected cleanly.
        Assert.False((await manager.VerifyTotpAsync("alice", "", ct)).Succeeded);
        Assert.False((await manager.VerifyTotpAsync("alice", "12345", ct)).Succeeded);
        Assert.False((await manager.VerifyTotpAsync("alice", "12345a", ct)).Succeeded);
        Assert.False((await manager.VerifyTotpAsync("alice", "123456\0", ct)).Succeeded);
        Assert.False((await manager.VerifyTotpAsync("alice", new string('1', 64), ct)).Succeeded);
        Assert.False((await manager.VerifyRecoveryCodeAsync("alice", "", ct)).Succeeded);
        Assert.False((await manager.VerifyRecoveryCodeAsync("alice", new string('A', 200), ct)).Succeeded);

        // Rule 14: telemetry tags contain NO secrets, codes, URIs, or user IDs.
        Assert.NotEmpty(observedTags);
        foreach (string tag in observedTags)
        {
            Assert.StartsWith("kern.auth.action=", tag, StringComparison.Ordinal);
            Assert.DoesNotContain(enrollment.SharedSecretBase32, tag, StringComparison.Ordinal);
            Assert.DoesNotContain(enrollCode, tag, StringComparison.Ordinal);
            Assert.DoesNotContain(recovery, tag, StringComparison.Ordinal);
            Assert.DoesNotContain("alice", tag, StringComparison.Ordinal);
        }

        Assert.Equal(3, await store.CountRemainingRecoveryCodesAsync("alice", ct));
    }

    [Fact]
    public async Task StepUpAndRule15Revocation_AndRateLimiting_WorkEndToEnd()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));
        RecordingRealtimeRevoker revoker = new();

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(timeProvider);
        builder.Services.AddSingleton<IKernRealtimeRevoker>(revoker);
        builder.Services.AddKernAuth(auth =>
        {
            auth.TotpIssuer = "Kern Test";
            auth.RecoveryCodeCount = 3;
        });
        builder.Services.AddKernRateLimiting(rl =>
        {
            rl.AddFixedWindow("totp-test", permitLimit: 2, window: TimeSpan.FromMinutes(1), KernRateLimitPartition.ByUserOrIp);
        });

        await using WebApplication app = builder.Build();
        app.UseKernAuth();
        app.UseKernRateLimiting();

        app.MapPost("/login/{userId}", async (HttpContext ctx, string userId, IKernSessionManager sessions) =>
        {
            ClaimsPrincipal principal = new(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, userId)],
                KernAuthDefaults.AuthenticationScheme));
            Guid sid = await sessions.SignInAsync(ctx, principal, cancellationToken: ctx.RequestAborted);
            return Results.Ok(new { sid });
        });

        app.MapPost("/sensitive", () => Results.Ok(new { ok = true }))
            .RequireAuthorization()
            .RequireRecentAuthentication(TimeSpan.FromMinutes(5));

        app.MapPost("/step-up", async (HttpContext ctx, IKernSessionManager sessions) =>
        {
            Guid newSid = await sessions.ElevateSessionAsync(ctx, "totp", ctx.RequestAborted);
            return Results.Ok(new { newSid });
        }).RequireAuthorization();

        app.MapPost("/totp-check", () => Results.Ok(new { ok = true }))
            .RequireAuthorization()
            .RequireRateLimiting("totp-test");

        app.MapGet("/api/me", (HttpContext ctx) => Results.Ok(new { user = ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) }))
            .RequireAuthorization();

        await app.StartAsync(ct);
        HttpClient client = app.GetTestClient();

        // Sign in session A and session B for the same user.
        (string cookieA, Guid sidA) = await LoginAsync(client, "bob", ct);
        (string cookieB, Guid sidB) = await LoginAsync(client, "bob", ct);

        // Fresh login satisfies step-up requirement.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Post, "/sensitive", cookieA, ct)).StatusCode);

        // Enrolling TOTP from session A must keep session A alive and revoke session B (Rule 15).
        IKernTwoFactorManager twoFactor = app.Services.GetRequiredService<IKernTwoFactorManager>();
        TotpEnrollmentStart enrollment = await twoFactor.BeginTotpEnrollmentAsync("bob", "bob@example.com", ct);
        string code = TotpCrypto.ComputeCode(
            TotpCrypto.DecodeBase32(enrollment.SharedSecretBase32),
            TotpCrypto.GetTimeStep(timeProvider.GetUtcNow()));
        TotpConfirmResult enabled = await twoFactor.ConfirmTotpEnrollmentAsync("bob", code, currentSessionId: sidA, ct);
        Assert.True(enabled.Succeeded);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, "/api/me", cookieA, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(client, HttpMethod.Get, "/api/me", cookieB, ct)).StatusCode);
        Assert.Contains(sidB.ToString("D"), revoker.RevokedSessionIds);
        Assert.DoesNotContain(sidA.ToString("D"), revoker.RevokedSessionIds);

        // After 6 minutes, step-up endpoint returns 403 step_up_required.
        timeProvider.Advance(TimeSpan.FromMinutes(6));
        using HttpResponseMessage staleResp = await SendAsync(client, HttpMethod.Post, "/sensitive", cookieA, ct);
        Assert.Equal(HttpStatusCode.Forbidden, staleResp.StatusCode);
        string staleBody = await staleResp.Content.ReadAsStringAsync(ct);
        Assert.Contains(KernAuthDefaults.StepUpRequiredError, staleBody, StringComparison.Ordinal);

        // API bearer token cannot satisfy RequireRecentAuthentication.
        IKernApiTokenManager apiTokens = app.Services.GetRequiredService<IKernApiTokenManager>();
        IssuedApiToken token = await apiTokens.CreateTokenAsync("bob", "cli", ["*"], cancellationToken: ct);
        using HttpRequestMessage bearerReq = new(HttpMethod.Post, new Uri("/sensitive", UriKind.Relative));
        bearerReq.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token.PlaintextToken}");
        using HttpResponseMessage bearerResp = await client.SendAsync(bearerReq, ct);
        Assert.Equal(HttpStatusCode.Forbidden, bearerResp.StatusCode);

        // Step-up elevation rotates cookie, revokes old session, and allows /sensitive again.
        using HttpResponseMessage elevateResp = await SendAsync(client, HttpMethod.Post, "/step-up", cookieA, ct);
        Assert.Equal(HttpStatusCode.OK, elevateResp.StatusCode);
        string elevatedCookie = ExtractCookie(elevateResp);
        NewSidDto elevatedDto = (await elevateResp.Content.ReadFromJsonAsync<NewSidDto>(ct))!;
        Assert.NotEqual(sidA, elevatedDto.NewSid);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Post, "/sensitive", elevatedCookie, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(client, HttpMethod.Get, "/api/me", cookieA, ct)).StatusCode);

        // Brute-force rate limiting: 2 allowed, 3rd returns 429 Too Many Requests.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Post, "/totp-check", elevatedCookie, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Post, "/totp-check", elevatedCookie, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await SendAsync(client, HttpMethod.Post, "/totp-check", elevatedCookie, ct)).StatusCode);

        // Disabling TOTP from elevated session revokes another active session (Rule 15).
        (string cookieC, Guid sidC) = await LoginAsync(client, "bob", ct);
        Assert.True(await twoFactor.DisableTotpAsync("bob", elevatedDto.NewSid, ct));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, "/api/me", elevatedCookie, ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(client, HttpMethod.Get, "/api/me", cookieC, ct)).StatusCode);
        Assert.Contains(sidC.ToString("D"), revoker.RevokedSessionIds);
    }

    [Fact]
    public void Validator_AggregatesMfaAndPasskeyStartupErrors()
    {
        KernAuthOptions options = new()
        {
            TotpIssuer = "Bad:Issuer\n",
            TotpAllowedDriftSteps = 5,
            RecoveryCodeCount = 0,
            PasskeyChallengeLifetime = TimeSpan.FromHours(2),
            PasskeyServerDomain = "https://example.com:8443/path",
        };

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernAuthValidator.Validate(options));
        Assert.Contains(ex.Errors, static e => e.Contains("TotpIssuer", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("TotpAllowedDriftSteps", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("RecoveryCodeCount", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("PasskeyChallengeLifetime", StringComparison.Ordinal));
        Assert.Contains(ex.Errors, static e => e.Contains("PasskeyServerDomain", StringComparison.Ordinal));
    }

    private static async Task<(string Cookie, Guid Sid)> LoginAsync(HttpClient client, string userId, CancellationToken ct)
    {
        using HttpResponseMessage resp = await client.PostAsync(new Uri($"/login/{userId}", UriKind.Relative), content: null, ct);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        SidDto? dto = await resp.Content.ReadFromJsonAsync<SidDto>(ct);
        return (ExtractCookie(resp), dto!.Sid);
    }

    private static string ExtractCookie(HttpResponseMessage response)
    {
        IEnumerable<string> setCookies = response.Headers.GetValues("Set-Cookie");
        return string.Join("; ", setCookies.Select(static c => c.Split(';', 2)[0].Trim()).Where(static c => c.Length > 0));
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        string cookie,
        CancellationToken ct)
    {
        using HttpRequestMessage request = new(method, new Uri(path, UriKind.Relative));
        request.Headers.TryAddWithoutValidation("Cookie", cookie);
        return await client.SendAsync(request, ct);
    }

    private sealed record SidDto(Guid Sid);
    private sealed record NewSidDto(Guid NewSid);

    private sealed class RecordingRealtimeRevoker : IKernRealtimeRevoker
    {
        public List<string> RevokedSessionIds { get; } = [];
        public List<string> RevokedUserIds { get; } = [];

        public Task RevokeSessionAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            RevokedSessionIds.Add(sessionId);
            return Task.CompletedTask;
        }

        public Task RevokeUserAsync(string userId, CancellationToken cancellationToken = default)
        {
            RevokedUserIds.Add(userId);
            return Task.CompletedTask;
        }
    }
}
