using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kern.Core;
using Kern.Core.Signing;
using Kern.Data.Idempotency;
using Kern.Playground.Bootstrap;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class SignedUrlTests
{
    private const string _keyV1 = "kern-signing-test-key-v1-0123456789abcdef";
    private const string _keyV2 = "kern-signing-test-key-v2-fedcba9876543210";

    [Fact]
    public void Validation_RejectsInvalidOptionsAndInputs()
    {
        Assert.Throws<ArgumentException>(() =>
            KernSigningValidation.ValidateOptions(new KernSigningOptions { SignatureQueryParam = "bad param" }));
        Assert.Throws<ArgumentException>(() =>
            KernSigningValidation.ValidateOptions(new KernSigningOptions { SignatureQueryParam = "expires" }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            KernSigningValidation.ValidateOptions(new KernSigningOptions { DefaultLifetime = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            KernSigningValidation.ValidateOptions(new KernSigningOptions { DefaultLifetime = TimeSpan.FromDays(40) }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            KernSigningValidation.ValidateOptions(new KernSigningOptions { ClockSkew = TimeSpan.FromMinutes(10) }));
        Assert.Throws<ArgumentException>(() =>
            KernSigningValidation.ValidateOptions(new KernSigningOptions { ActiveKeyId = "v1" }));

        KernSigningOptions shortKey = new();
        shortKey.SigningKeys["v1"] = "too-short";
        Assert.Throws<ArgumentException>(() => KernSigningValidation.ValidateOptions(shortKey));

        KernSigningOptions multiNoActive = new();
        multiNoActive.SigningKeys["v1"] = _keyV1;
        multiNoActive.SigningKeys["v2"] = _keyV2;
        Assert.Throws<ArgumentException>(() => KernSigningValidation.ValidateOptions(multiNoActive));

        KernSigningOptions unknownActive = new() { ActiveKeyId = "v3" };
        unknownActive.SigningKeys["v1"] = _keyV1;
        Assert.Throws<ArgumentException>(() => KernSigningValidation.ValidateOptions(unknownActive));

        Assert.Throws<ArgumentException>(() => KernSigningValidation.NormalizeAndValidatePath("no-slash"));
        Assert.Throws<ArgumentException>(() => KernSigningValidation.NormalizeAndValidatePath("/path#fragment"));
        Assert.Throws<ArgumentException>(() => KernSigningValidation.NormalizeHttpMethod("GET!"));
    }

    [Fact]
    public void DataProtectionMode_SignsVerifiesReorderedQueries_AndRejectsTamperingOrExpiry()
    {
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero));
        IDataProtectionProvider dp = DataProtectionProvider.Create("Kern.Signing.Test");
        KernUrlSigner signer = new(new KernSigningOptions(), clock, dp);

        string signed = signer.SignPath(
            "/unsubscribe",
            lifetime: TimeSpan.FromMinutes(5),
            query: [new("topic", "weekly"), new("user", "42")]);

        SignedUrlVerificationResult valid = signer.VerifyPath(signed);
        Assert.True(valid.IsValid);
        Assert.Equal(SignedUrlFailureReason.None, valid.FailureReason);
        Assert.Equal(clock.GetUtcNow().AddMinutes(5), valid.ExpiresAt);

        // Reordering query parameters still verifies cleanly.
        int qIdx = signed.IndexOf('?', StringComparison.Ordinal);
        string[] parts = signed[(qIdx + 1)..].Split('&');
        Array.Reverse(parts);
        string reordered = $"{signed[..qIdx]}?{string.Join('&', parts)}";
        Assert.True(signer.VerifyPath(reordered).IsValid);

        // Tampering path, query, method, or signature fails.
        Assert.Equal(SignedUrlFailureReason.InvalidSignature, signer.VerifyPath(signed.Replace("/unsubscribe", "/other", StringComparison.Ordinal)).FailureReason);
        Assert.Equal(SignedUrlFailureReason.InvalidSignature, signer.VerifyPath(signed.Replace("user=42", "user=43", StringComparison.Ordinal)).FailureReason);
        Assert.Equal(SignedUrlFailureReason.InvalidSignature, signer.VerifyPath(signed + "&extra=1").FailureReason);
        Assert.Equal(SignedUrlFailureReason.InvalidSignature, signer.VerifyPath(signed, httpMethod: "POST").FailureReason);
        Assert.Equal(SignedUrlFailureReason.InvalidSignature, signer.VerifyPath(signed + "A").FailureReason);

        // Reserved query parameters cannot be passed by caller.
        Assert.Throws<ArgumentException>(() => signer.SignPath("/unsubscribe?signature=fake"));
        Assert.Throws<ArgumentException>(() => signer.SignPath("/unsubscribe?expires=123"));

        // Expiration respects ClockSkew (5s) and fails once exceeded.
        clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(4));
        Assert.True(signer.VerifyPath(signed).IsValid);

        clock.Advance(TimeSpan.FromSeconds(2));
        SignedUrlVerificationResult expired = signer.VerifyPath(signed);
        Assert.False(expired.IsValid);
        Assert.Equal(SignedUrlFailureReason.Expired, expired.FailureReason);
    }

    [Fact]
    public void HmacKeyRing_SupportsZeroDowntimeKeyRotation_AndRejectsRemovedKeys()
    {
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero));

        // Phase 1: sign with v1.
        KernSigningOptions optsV1 = new() { ActiveKeyId = "v1" };
        optsV1.SigningKeys["v1"] = _keyV1;
        KernUrlSigner signerV1 = new(optsV1, clock);
        string signedByV1 = signerV1.SignPath("/exports/report.csv", TimeSpan.FromHours(1));

        // Phase 2: rotate active key to v2 while keeping v1 in ring.
        KernSigningOptions optsV2 = new() { ActiveKeyId = "v2" };
        optsV2.SigningKeys["v1"] = _keyV1;
        optsV2.SigningKeys["v2"] = _keyV2;
        KernUrlSigner signerV2 = new(optsV2, clock);

        Assert.True(signerV2.VerifyPath(signedByV1).IsValid);
        string signedByV2 = signerV2.SignPath("/exports/report.csv", TimeSpan.FromHours(1));
        Assert.Contains("kid=v2", signedByV2, StringComparison.Ordinal);
        Assert.True(signerV2.VerifyPath(signedByV2).IsValid);

        // Phase 3: retire v1 -> v1 URLs fail, v2 URLs keep working.
        KernSigningOptions optsV2Only = new() { ActiveKeyId = "v2" };
        optsV2Only.SigningKeys["v2"] = _keyV2;
        KernUrlSigner signerV2Only = new(optsV2Only, clock);

        Assert.False(signerV2Only.VerifyPath(signedByV1).IsValid);
        Assert.True(signerV2Only.VerifyPath(signedByV2).IsValid);

        // Unknown kid fails with UnknownKeyId.
        Assert.Equal(
            SignedUrlFailureReason.UnknownKeyId,
            signerV2Only.VerifyPath(signedByV2.Replace("kid=v2", "kid=v99", StringComparison.Ordinal)).FailureReason);
    }

    [Fact]
    public async Task EndpointFilter_EnforcesSignatureAndSingleUseReplayAtomically()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero));
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            TimeProvider = clock,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Packages.Add(new KernIdempotencyPackage());
        options.Packages.Add(new KernSigningPackage(static s =>
        {
            s.SigningKeys["v1"] = _keyV1;
            s.ActiveKeyId = "v1";
        }));
        options.Routes.Api = static api =>
        {
            api.MapGet("/reusable", static () => Results.Ok(new { ok = true }))
                .RequireValidSignature();
            api.MapPost("/once", static () => Results.Ok(new { consumed = true }))
                .RequireValidSignature(singleUse: true);
        };

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();
        IKernUrlSigner signer = app.Services.GetRequiredService<IKernUrlSigner>();

        // Missing signature -> 403 problem+json with no leaked secrets.
        HttpResponseMessage missingResp = await client.GetAsync(new Uri("/api/reusable", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.Forbidden, missingResp.StatusCode);
        Assert.Equal("application/problem+json", missingResp.Content.Headers.ContentType?.MediaType);
        string missingBody = await missingResp.Content.ReadAsStringAsync(ct);
        Assert.DoesNotContain(_keyV1, missingBody, StringComparison.Ordinal);

        // Valid reusable signed URL succeeds multiple times.
        string reusableUrl = signer.SignPath("/api/reusable", TimeSpan.FromMinutes(10));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri(reusableUrl, UriKind.Relative), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri(reusableUrl, UriKind.Relative), ct)).StatusCode);

        // Single-use signed URL allows exactly 1 winner under a 16-way concurrent race.
        string singleUseUrl = signer.SignPath("/api/once", TimeSpan.FromMinutes(10), httpMethod: "POST");
        HttpResponseMessage[] raceResults = await Task.WhenAll(
            Enumerable.Range(0, 16).Select(_ => client.PostAsync(new Uri(singleUseUrl, UriKind.Relative), content: null, ct)));

        Assert.Equal(1, raceResults.Count(static r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(15, raceResults.Count(static r => r.StatusCode == HttpStatusCode.Forbidden));
    }

    [Fact]
    public async Task SingleUse_WithoutIdempotencyStore_FailsClosed()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero));
        KernSigningOptions opts = new();
        opts.SigningKeys["v1"] = _keyV1;
        KernUrlSigner signer = new(opts, clock, idempotencyStore: null);

        string signed = signer.SignPath("/api/once", TimeSpan.FromMinutes(5), httpMethod: "POST");
        int qIdx = signed.IndexOf('?', StringComparison.Ordinal);
        DefaultHttpContext ctx = new();
        ctx.Request.Method = "POST";
        ctx.Request.Path = signed[..qIdx];
        ctx.Request.QueryString = new QueryString(signed[qIdx..]);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            signer.VerifyAndConsumeRequestAsync(ctx.Request, singleUse: true, cancellationToken: ct));
    }

    [Fact]
    public async Task Playground_SignedTaskShareRoundTrip_WorksAndRejectsTampering()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = AppOptions.Create(databaseConnectionString: null, redisConnectionString: null, redisKeyPrefix: null);
        options.EnableStaticAssets = false;
        options.ConfigureBuilder = static builder => builder.WebHost.UseTestServer();

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();

        // Create a task
        HttpResponseMessage createResp = await client.PostAsJsonAsync(
            new Uri("/api/tasks", UriKind.Relative),
            new { title = "Signed share demo task", notes = "Verify signed URL" },
            ct);
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        using JsonDocument createdDoc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync(ct));
        int taskId = createdDoc.RootElement.GetProperty("id").GetInt32();

        // Mint temporary signed share URL
        HttpResponseMessage shareResp = await client.PostAsync(
            new Uri($"/api/tasks/{taskId}/share", UriKind.Relative),
            content: null,
            ct);
        Assert.Equal(HttpStatusCode.OK, shareResp.StatusCode);
        using JsonDocument shareDoc = JsonDocument.Parse(await shareResp.Content.ReadAsStringAsync(ct));
        string signedUrl = shareDoc.RootElement.GetProperty("url").GetString()!;

        // Valid signed URL reads the task
        HttpResponseMessage readResp = await client.GetAsync(new Uri(signedUrl, UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.OK, readResp.StatusCode);
        string taskBody = await readResp.Content.ReadAsStringAsync(ct);
        Assert.Contains("Signed share demo task", taskBody, StringComparison.Ordinal);

        // Tampering the URL is rejected with 403
        HttpResponseMessage tamperedResp = await client.GetAsync(new Uri(signedUrl + "x", UriKind.Relative), ct);
        Assert.Equal(HttpStatusCode.Forbidden, tamperedResp.StatusCode);
    }
}
