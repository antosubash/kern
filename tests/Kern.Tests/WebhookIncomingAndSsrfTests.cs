using System.Net;
using System.Net.Sockets;
using System.Text;
using Kern.Core;
using Kern.Core.Idempotency;
using Kern.Core.Webhooks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class WebhookIncomingAndSsrfTests
{
    private const string _primarySecret = "whsec_primary_test_secret_12345";
    private const string _previousSecret = "whsec_previous_test_secret_67890";
    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 31, 1, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task IncomingWebhook_AcceptsValidSignatureRotationAndSeparateTimestamp()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        await using WebApplication app = await StartVerificationAppAsync(timeProvider, ct);
        using HttpClient client = app.GetTestClient();

        const string body = """{"eventType":"task.completed","id":42}""";
        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
        long nowUnix = _fixedNow.ToUnixTimeSeconds();

        // Primary secret with combined t=,v1= header
        string sig = WebhookSignature.ComputeSignatureHex(_primarySecret, nowUnix, bodyBytes);
        using HttpResponseMessage ok = await SendSignedAsync(
            client,
            "/webhooks/primary",
            body,
            WebhookSignature.FormatTimestampedHeader(nowUnix, sig),
            deliveryId: "deliv-1",
            ct: ct);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        // Previous secret accepted during rotation
        string prevSig = WebhookSignature.ComputeSignatureHex(_previousSecret, nowUnix, bodyBytes);
        using HttpResponseMessage rotated = await SendSignedAsync(
            client,
            "/webhooks/primary",
            body,
            WebhookSignature.FormatTimestampedHeader(nowUnix, prevSig),
            deliveryId: "deliv-2",
            ct: ct);
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);

        // Separate timestamp header with sha256= prefix
        using HttpRequestMessage separateReq = new(HttpMethod.Post, new Uri("/webhooks/separate", UriKind.Relative))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        separateReq.Headers.TryAddWithoutValidation("X-Hub-Signature-256", $"sha256={sig}");
        separateReq.Headers.TryAddWithoutValidation("X-Hub-Timestamp", nowUnix.ToString(System.Globalization.CultureInfo.InvariantCulture));
        separateReq.Headers.TryAddWithoutValidation("X-Kern-Delivery-Id", "deliv-3");
        using HttpResponseMessage separateOk = await client.SendAsync(separateReq, ct);
        Assert.Equal(HttpStatusCode.OK, separateOk.StatusCode);
    }

    [Fact]
    public async Task IncomingWebhook_RejectsBadSignatureTamperedBodyAndOutOfToleranceTimestamps()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        await using WebApplication app = await StartVerificationAppAsync(timeProvider, ct);
        using HttpClient client = app.GetTestClient();

        const string body = """{"eventType":"task.completed","id":1}""";
        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
        long nowUnix = _fixedNow.ToUnixTimeSeconds();
        string validSig = WebhookSignature.ComputeSignatureHex(_primarySecret, nowUnix, bodyBytes);

        // Missing header
        using HttpResponseMessage missing = await SendSignedAsync(client, "/webhooks/primary", body, signatureHeader: null, ct: ct);
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);

        // Bad signature
        string badSig = new('a', 64);
        using HttpResponseMessage invalid = await SendSignedAsync(
            client,
            "/webhooks/primary",
            body,
            WebhookSignature.FormatTimestampedHeader(nowUnix, badSig),
            ct: ct);
        Assert.Equal(HttpStatusCode.Unauthorized, invalid.StatusCode);

        // Malformed header (unknown parameter per Rule 11)
        using HttpResponseMessage unknownParam = await SendSignedAsync(
            client,
            "/webhooks/primary",
            body,
            $"t={nowUnix},v1={validSig},v9=unexpected",
            ct: ct);
        Assert.Equal(HttpStatusCode.Unauthorized, unknownParam.StatusCode);

        // Tampered payload
        using HttpResponseMessage tampered = await SendSignedAsync(
            client,
            "/webhooks/primary",
            """{"eventType":"task.completed","id":2}""",
            WebhookSignature.FormatTimestampedHeader(nowUnix, validSig),
            ct: ct);
        Assert.Equal(HttpStatusCode.Unauthorized, tampered.StatusCode);

        // Expired timestamp (> 5 min past)
        long expiredUnix = _fixedNow.AddMinutes(-6).ToUnixTimeSeconds();
        string expiredSig = WebhookSignature.ComputeSignatureHex(_primarySecret, expiredUnix, bodyBytes);
        using HttpResponseMessage expired = await SendSignedAsync(
            client,
            "/webhooks/primary",
            body,
            WebhookSignature.FormatTimestampedHeader(expiredUnix, expiredSig),
            ct: ct);
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);

        // Far-future timestamp (> 5 min future)
        long futureUnix = _fixedNow.AddMinutes(6).ToUnixTimeSeconds();
        string futureSig = WebhookSignature.ComputeSignatureHex(_primarySecret, futureUnix, bodyBytes);
        using HttpResponseMessage future = await SendSignedAsync(
            client,
            "/webhooks/primary",
            body,
            WebhookSignature.FormatTimestampedHeader(futureUnix, futureSig),
            ct: ct);
        Assert.Equal(HttpStatusCode.Unauthorized, future.StatusCode);

        // Oversized payload rejected with 413 before processing
        string hugeBody = new('x', 1024);
        byte[] hugeBytes = Encoding.UTF8.GetBytes(hugeBody);
        string hugeSig = WebhookSignature.ComputeSignatureHex(_primarySecret, nowUnix, hugeBytes);
        using HttpResponseMessage tooLarge = await SendSignedAsync(
            client,
            "/webhooks/tiny",
            hugeBody,
            WebhookSignature.FormatTimestampedHeader(nowUnix, hugeSig),
            ct: ct);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
    }

    [Fact]
    public async Task IncomingWebhook_EnforcesReplayProtectionAndReleasesOn500()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        await using WebApplication app = await StartVerificationAppAsync(timeProvider, ct);
        using HttpClient client = app.GetTestClient();

        const string body = """{"eventType":"task.completed","id":7}""";
        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
        long nowUnix = _fixedNow.ToUnixTimeSeconds();
        string header = WebhookSignature.FormatTimestampedHeader(
            nowUnix,
            WebhookSignature.ComputeSignatureHex(_primarySecret, nowUnix, bodyBytes));

        // Same delivery ID rejected on replay
        using HttpResponseMessage first = await SendSignedAsync(client, "/webhooks/primary", body, header, "replay-id-1", ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using HttpResponseMessage replay = await SendSignedAsync(client, "/webhooks/primary", body, header, "replay-id-1", ct);
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);

        // Same delivery ID with different payload also rejected
        const string altBody = """{"eventType":"task.completed","id":8}""";
        string altHeader = WebhookSignature.FormatTimestampedHeader(
            nowUnix,
            WebhookSignature.ComputeSignatureHex(_primarySecret, nowUnix, Encoding.UTF8.GetBytes(altBody)));
        using HttpResponseMessage replayMismatch = await SendSignedAsync(client, "/webhooks/primary", altBody, altHeader, "replay-id-1", ct);
        Assert.Equal(HttpStatusCode.Conflict, replayMismatch.StatusCode);

        // Replay protection works even without delivery ID header (signature + payload hash)
        using HttpResponseMessage noId1 = await SendSignedAsync(client, "/webhooks/primary", body, header, deliveryId: null, ct: ct);
        Assert.Equal(HttpStatusCode.OK, noId1.StatusCode);
        using HttpResponseMessage noId2 = await SendSignedAsync(client, "/webhooks/primary", body, header, deliveryId: null, ct: ct);
        Assert.Equal(HttpStatusCode.Conflict, noId2.StatusCode);

        // Handler returning 500 releases claim so sender retry can succeed.
        using HttpResponseMessage failAttempt = await SendSignedAsync(client, "/webhooks/flaky", body, header, "flaky-id-1", ct);
        Assert.Equal(HttpStatusCode.InternalServerError, failAttempt.StatusCode);
        using HttpResponseMessage retryAttempt = await SendSignedAsync(client, "/webhooks/flaky", body, header, "flaky-id-1", ct);
        Assert.Equal(HttpStatusCode.OK, retryAttempt.StatusCode);
    }

    [Fact]
    public void Validator_CollectsAllProblemsAtOnce()
    {
        KernWebhookOptions options = new()
        {
            MaxPayloadBytes = 0,
            MaxAttempts = 0,
            InitialBackoff = TimeSpan.FromMinutes(2),
            MaxBackoff = TimeSpan.FromSeconds(10),
            AutoDisableThreshold = 0,
            RequestTimeout = TimeSpan.FromMinutes(5),
            Queue = "BAD QUEUE",
        };
        options.AddScheme("bad scheme!", scheme =>
        {
            scheme.SignatureHeaderName = "Bad Header";
            scheme.TimestampTolerance = TimeSpan.Zero;
            scheme.ReplayTtl = TimeSpan.Zero;
            scheme.MaxRequestBodyBytes = -1;
        });

        IReadOnlyList<string> errors = KernWebhookValidator.CollectErrors(options);
        Assert.True(errors.Count >= 10, $"Expected all validation problems collected at once, got {errors.Count}.");
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.255.255.254")]
    [InlineData("10.0.0.1")]
    [InlineData("10.255.255.255")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.254")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.169.254")]
    [InlineData("0.0.0.0")]
    [InlineData("100.64.0.1")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("fe80::1")]
    [InlineData("fc00::1")]
    [InlineData("fd12:3456:789a::1")]
    [InlineData("ff02::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("::ffff:10.0.0.5")]
    [InlineData("::ffff:172.16.5.4")]
    [InlineData("::ffff:192.168.1.10")]
    [InlineData("::ffff:0.0.0.0")]
    [InlineData("64:ff9b::127.0.0.1")]
    [InlineData("64:ff9b::169.254.169.254")]
    [InlineData("2001:0000::1")]
    [InlineData("2002:7f00:0001::1")]
    public void SsrfGuard_BlocksPrivateLoopbackMetadataAndMappedAddresses(string ipText)
    {
        IPAddress ip = IPAddress.Parse(ipText);
        Assert.True(WebhookSsrfGuard.IsBlockedAddress(ip), $"Expected {ipText} to be blocked.");
    }

    [Theory]
    [InlineData("93.184.216.34")]
    [InlineData("1.1.1.1")]
    [InlineData("8.8.8.8")]
    [InlineData("2606:2800:220:1:248:1893:25c8:1946")]
    public void SsrfGuard_AllowsPublicAddresses(string ipText)
    {
        IPAddress ip = IPAddress.Parse(ipText);
        Assert.False(WebhookSsrfGuard.IsBlockedAddress(ip), $"Expected {ipText} to be allowed.");
    }

    [Theory]
    [InlineData("https://127.0.0.1/hook")]
    [InlineData("https://169.254.169.254/latest/meta-data/")]
    [InlineData("https://[::1]/hook")]
    [InlineData("https://[::ffff:127.0.0.1]/hook")]
    [InlineData("https://[::ffff:169.254.169.254]/hook")]
    public async Task SsrfGuard_SocketsHandlerBlocksLiteralLoopbackAndMappedUrls(string endpoint)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using SocketsHttpHandler handler = WebhookSsrfGuard.CreateSocketsHandler(allowPrivateNetworks: false);
        using HttpMessageInvoker invoker = new(handler);
        using HttpRequestMessage request = new(HttpMethod.Post, new Uri(endpoint));

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => invoker.SendAsync(request, ct));
        Assert.IsType<WebhookSsrfException>(ex.InnerException);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("10.0.0.5")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::1")]
    public async Task SsrfGuard_SocketsHandlerBlocksResolvedPrivateAddresses(string resolvedIp)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using SocketsHttpHandler handler = WebhookSsrfGuard.CreateSocketsHandler(
            allowPrivateNetworks: false,
            dnsResolver: (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Parse(resolvedIp)]));
        using HttpMessageInvoker invoker = new(handler);
        using HttpRequestMessage request = new(HttpMethod.Post, new Uri("https://attacker.example.com/hook"));

        HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => invoker.SendAsync(request, ct));
        Assert.IsType<WebhookSsrfException>(ex.InnerException);
    }

    [Fact]
    public async Task SsrfGuard_SocketsHandlerBlocksRealLoopbackAndDoesNotFollowRedirects()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        Task serverTask = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync(ct);
            await using NetworkStream stream = client.GetStream();
            byte[] reqBuf = new byte[1024];
            _ = await stream.ReadAsync(reqBuf, ct);
            byte[] response = Encoding.ASCII.GetBytes(
                "HTTP/1.1 302 Found\r\nLocation: http://169.254.169.254/latest/meta-data/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(response, ct);
        }, ct);

        // Default handler must block loopback outright.
        using (SocketsHttpHandler blockedHandler = WebhookSsrfGuard.CreateSocketsHandler(allowPrivateNetworks: false))
        using (HttpMessageInvoker blockedInvoker = new(blockedHandler))
        using (HttpRequestMessage blockedReq = new(HttpMethod.Post, new Uri($"http://127.0.0.1:{port}/hook")))
        {
            HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => blockedInvoker.SendAsync(blockedReq, ct));
            Assert.IsType<WebhookSsrfException>(ex.InnerException);
        }

        // With AllowPrivateNetworks opted in for local test harness, redirects must STILL NOT be followed.
        using (SocketsHttpHandler loopbackHandler = WebhookSsrfGuard.CreateSocketsHandler(allowPrivateNetworks: true))
        using (HttpMessageInvoker loopbackInvoker = new(loopbackHandler))
        using (HttpRequestMessage redirectReq = new(HttpMethod.Post, new Uri($"http://127.0.0.1:{port}/hook")))
        {
            using HttpResponseMessage response = await loopbackInvoker.SendAsync(redirectReq, ct);
            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        }

        await serverTask;
    }

    private static async Task<WebApplication> StartVerificationAppAsync(TimeProvider timeProvider, CancellationToken ct)
    {
        int flakyCalls = 0;

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
            ConfigureServices = services =>
            {
                services.AddSingleton(timeProvider);
                services.AddSingleton<IIdempotencyStore>(new InMemoryIdempotencyStore(timeProvider));
                services.AddKernWebhookVerification(static webhooks =>
                {
                    webhooks.AddScheme("primary", static scheme =>
                    {
                        scheme.Secret = _primarySecret;
                        scheme.PreviousSecret = _previousSecret;
                    });
                    webhooks.AddScheme("separate", static scheme =>
                    {
                        scheme.Secret = _primarySecret;
                        scheme.Format = WebhookSignatureFormat.HexWithSeparateTimestamp;
                        scheme.SignatureHeaderName = "X-Hub-Signature-256";
                        scheme.TimestampHeaderName = "X-Hub-Timestamp";
                    });
                    webhooks.AddScheme("tiny", static scheme =>
                    {
                        scheme.Secret = _primarySecret;
                        scheme.MaxRequestBodyBytes = 128;
                    });
                });
            },
            ConfigureMiddleware = static app => app.UseKernWebhookBuffering(),
        };

        options.Routes.Web = routes =>
        {
            routes.MapPost("/webhooks/primary", static async (HttpContext ctx) =>
            {
                using StreamReader reader = new(ctx.Request.Body, Encoding.UTF8, leaveOpen: true);
                string body = await reader.ReadToEndAsync(ctx.RequestAborted);
                return TypedResults.Ok(new { length = body.Length });
            }).VerifyWebhookSignature("primary");

            routes.MapPost("/webhooks/separate", static () => TypedResults.Ok(new { ok = true }))
                .VerifyWebhookSignature("separate");

            routes.MapPost("/webhooks/tiny", static () => TypedResults.Ok(new { ok = true }))
                .VerifyWebhookSignature("tiny");

            routes.MapPost("/webhooks/flaky", () =>
            {
                int current = Interlocked.Increment(ref flakyCalls);
                return current == 1 ? Results.StatusCode(StatusCodes.Status500InternalServerError) : Results.Ok(new { ok = true });
            }).VerifyWebhookSignature("primary");
        };

        WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);
        return app;
    }

    private static async Task<HttpResponseMessage> SendSignedAsync(
        HttpClient client,
        string path,
        string body,
        string? signatureHeader,
        string? deliveryId = null,
        CancellationToken ct = default)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, new Uri(path, UriKind.Relative))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (signatureHeader is not null)
        {
            request.Headers.TryAddWithoutValidation(WebhookDefaults.SignatureHeaderName, signatureHeader);
        }

        if (deliveryId is not null)
        {
            request.Headers.TryAddWithoutValidation(WebhookDefaults.DeliveryIdHeaderName, deliveryId);
        }

        return await client.SendAsync(request, ct);
    }
}
