using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Kern.Core;
using Kern.Core.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;

namespace Kern.Tests;

public sealed partial class SecurityHeadersBenchmarkAndStressTests
{
    private const int _warmupRequests = 500;
    private const int _measuredRequests = 5000;
    private const double _maxAllowedOverheadRatio = 10.0;
    private const string _allowedOrigin = "https://app.example.com";
    private const string _disallowedOrigin = "https://evil.example.com";
    private static readonly Uri _pingUri = new("/api/ping", UriKind.Relative);
    private static readonly Uri _pageUri = new("/page", UriKind.Relative);

    [Fact]
    public async Task SecurityHeadersMiddleware_ThroughputAndOverheadBenchmark()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        WebApplicationBuilder rawBuilder = WebApplication.CreateBuilder([]);
        rawBuilder.WebHost.UseTestServer();
        await using WebApplication rawApp = rawBuilder.Build();
        rawApp.MapGet("/api/ping", static () => "pong");
        await rawApp.StartAsync(ct);

        KernOptions baselineOptions = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        baselineOptions.Routes.Api = static api => api.MapGet("/ping", static () => "pong");
        await using WebApplication baselineApp = KernApp.Build([], baselineOptions);
        await baselineApp.StartAsync(ct);

        KernOptions securedOptions = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        securedOptions.Packages.Add(new KernSecurityPackage(static security =>
        {
            security.DefaultCorsPolicyName = "api";
            security.AddCorsPolicy("api", static policy =>
            {
                policy.AllowedOrigins.Add(_allowedOrigin);
                policy.AllowCredentials = true;
                policy.PreflightMaxAge = TimeSpan.FromMinutes(10);
            });
        }));
        securedOptions.Routes.Api = static api => api.MapGet("/ping", static () => "pong");
        await using WebApplication securedApp = KernApp.Build([], securedOptions);
        await securedApp.StartAsync(ct);

        using HttpClient rawClient = rawApp.GetTestClient();
        using HttpClient baselineClient = baselineApp.GetTestClient();
        using HttpClient securedClient = securedApp.GetTestClient();

        HotPathBenchmarkMetrics.BenchmarkResult rawResult = await HotPathBenchmarkMetrics.MeasureAsync(
            "Raw Minimal API (/api/ping)",
            _warmupRequests,
            _measuredRequests,
            async _ => await SendPingAsync(rawClient, expectSecurityHeaders: false, ct));

        HotPathBenchmarkMetrics.BenchmarkResult baselineResult = await HotPathBenchmarkMetrics.MeasureAsync(
            "KernApp default (/api/ping)",
            _warmupRequests,
            _measuredRequests,
            async _ => await SendPingAsync(baselineClient, expectSecurityHeaders: false, ct));

        HotPathBenchmarkMetrics.BenchmarkResult securedResult = await HotPathBenchmarkMetrics.MeasureAsync(
            "KernApp + KernSecurityPackage (/api/ping)",
            _warmupRequests,
            _measuredRequests,
            async _ => await SendPingAsync(securedClient, expectSecurityHeaders: true, ct));

        double baselineVsRaw = baselineResult.TotalMs / Math.Max(rawResult.TotalMs, 0.001);
        double securedVsRaw = securedResult.TotalMs / Math.Max(rawResult.TotalMs, 0.001);
        double securedVsBaseline = securedResult.TotalMs / Math.Max(baselineResult.TotalMs, 0.001);

        HotPathBenchmarkMetrics.WriteResult(rawResult);
        HotPathBenchmarkMetrics.WriteResult(baselineResult);
        HotPathBenchmarkMetrics.WriteResult(securedResult);
        HotPathBenchmarkMetrics.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Overhead ratio: Kern/Raw={baselineVsRaw:F2}x, Kern+Security/Raw={securedVsRaw:F2}x, Security/Kern={securedVsBaseline:F2}x"));

        await securedApp.StopAsync(ct);
        await baselineApp.StopAsync(ct);
        await rawApp.StopAsync(ct);

        Assert.True(
            securedVsRaw < _maxAllowedOverheadRatio,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Expected Kern+Security overhead < {_maxAllowedOverheadRatio:F1}x raw Minimal API, got {securedVsRaw:F2}x."));
    }

    [Fact]
    public async Task ConcurrentRequests_GenerateUniqueCspNoncesAndEnforceCorsUnderLoad()
    {
        const int workers = 32;
        const int requestsPerWorker = 150;
        const int totalRequests = workers * requestsPerWorker;
        CancellationToken ct = TestContext.Current.CancellationToken;

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Packages.Add(new KernSecurityPackage(static security =>
        {
            security.DefaultCorsPolicyName = "api";
            security.AddCorsPolicy("api", static policy =>
            {
                policy.AllowedOrigins.Add(_allowedOrigin);
                policy.AllowCredentials = true;
                policy.AllowedMethods.Add("GET");
                policy.AllowedMethods.Add("POST");
            });
        }));
        options.Routes.Web = static web =>
        {
            web.MapGet("/page", static (HttpContext ctx) =>
            {
                string nonce = KernCspNonce.Get(ctx) ?? string.Empty;
                return Results.Content(
                    $"<!doctype html><html><head><script nonce=\"{nonce}\"></script></head><body>ok</body></html>",
                    "text/html; charset=utf-8");
            });
        };

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);

        using HttpClient client = app.GetTestClient();
        ConcurrentDictionary<string, byte> seenNonces = new(StringComparer.Ordinal);
        int duplicateNonces = 0;
        int disallowedCorsLeaks = 0;
        int missingAllowedCors = 0;
        int missingSecurityHeaders = 0;
        int bodyNonceMismatches = 0;
        double[] latenciesMs = new double[totalRequests];

        long totalStart = Stopwatch.GetTimestamp();

        Task[] tasks = new Task[workers];
        for (int worker = 0; worker < workers; worker++)
        {
            int workerIndex = worker;
            tasks[worker] = Task.Run(async () =>
            {
                for (int i = 0; i < requestsPerWorker; i++)
                {
                    int sampleIndex = (workerIndex * requestsPerWorker) + i;
                    bool sendAllowedOrigin = (sampleIndex & 1) == 0;
                    string origin = sendAllowedOrigin ? _allowedOrigin : _disallowedOrigin;

                    using HttpRequestMessage request = new(HttpMethod.Get, _pageUri);
                    request.Headers.Add("Origin", origin);

                    long opStart = Stopwatch.GetTimestamp();
                    using HttpResponseMessage response = await client.SendAsync(request, ct);
                    string body = await response.Content.ReadAsStringAsync(ct);
                    latenciesMs[sampleIndex] = Stopwatch.GetElapsedTime(opStart).TotalMilliseconds;

                    Assert.Equal(HttpStatusCode.OK, response.StatusCode);

                    bool hasNosniff = response.Headers.TryGetValues("X-Content-Type-Options", out IEnumerable<string>? xcto)
                        && string.Equals(xcto.SingleOrDefault(), "nosniff", StringComparison.Ordinal);
                    bool hasFrame = response.Headers.TryGetValues("X-Frame-Options", out IEnumerable<string>? xfo)
                        && string.Equals(xfo.SingleOrDefault(), "DENY", StringComparison.Ordinal);
                    bool hasReferrer = response.Headers.TryGetValues("Referrer-Policy", out IEnumerable<string>? rp)
                        && !string.IsNullOrWhiteSpace(rp.SingleOrDefault());
                    bool hasCsp = response.Headers.TryGetValues(KernSecurityHeadersMiddleware.ContentSecurityPolicyHeader, out IEnumerable<string>? cspValues);

                    if (!hasNosniff || !hasFrame || !hasReferrer || !hasCsp)
                    {
                        Interlocked.Increment(ref missingSecurityHeaders);
                        continue;
                    }

                    string csp = cspValues!.Single();
                    Match headerMatch = HeaderNonceRegex().Match(csp);
                    Match bodyMatch = ScriptNonceRegex().Match(body);
                    if (!headerMatch.Success || !bodyMatch.Success)
                    {
                        Interlocked.Increment(ref bodyNonceMismatches);
                    }
                    else
                    {
                        string headerNonce = headerMatch.Groups[1].Value;
                        string bodyNonce = bodyMatch.Groups[1].Value;
                        if (!string.Equals(headerNonce, bodyNonce, StringComparison.Ordinal))
                        {
                            Interlocked.Increment(ref bodyNonceMismatches);
                        }

                        if (!seenNonces.TryAdd(headerNonce, 0))
                        {
                            Interlocked.Increment(ref duplicateNonces);
                        }
                    }

                    bool hasAcao = response.Headers.TryGetValues("Access-Control-Allow-Origin", out IEnumerable<string>? acaoValues);
                    if (sendAllowedOrigin)
                    {
                        if (!hasAcao || !string.Equals(acaoValues!.SingleOrDefault(), _allowedOrigin, StringComparison.Ordinal))
                        {
                            Interlocked.Increment(ref missingAllowedCors);
                        }
                    }
                    else if (hasAcao)
                    {
                        Interlocked.Increment(ref disallowedCorsLeaks);
                    }
                }
            }, ct);
        }

        await Task.WhenAll(tasks);
        TimeSpan totalElapsed = Stopwatch.GetElapsedTime(totalStart);
        await app.StopAsync(ct);

        Array.Sort(latenciesMs);
        double rps = totalRequests / Math.Max(totalElapsed.TotalSeconds, double.Epsilon);
        double p50 = latenciesMs[(int)Math.Ceiling(0.50 * totalRequests) - 1];
        double p95 = latenciesMs[(int)Math.Ceiling(0.95 * totalRequests) - 1];
        double p99 = latenciesMs[(int)Math.Ceiling(0.99 * totalRequests) - 1];

        HotPathBenchmarkMetrics.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Security stress ({workers} workers x {requestsPerWorker} req = {totalRequests}): {totalElapsed.TotalMilliseconds:F2} ms | {rps:F0} RPS | p50={p50:F4} ms p95={p95:F4} ms p99={p99:F4} ms | uniqueNonces={seenNonces.Count}"));

        Assert.Equal(0, missingSecurityHeaders);
        Assert.Equal(0, bodyNonceMismatches);
        Assert.Equal(0, duplicateNonces);
        Assert.Equal(0, disallowedCorsLeaks);
        Assert.Equal(0, missingAllowedCors);
        Assert.Equal(totalRequests, seenNonces.Count);
    }

    private static async ValueTask SendPingAsync(HttpClient client, bool expectSecurityHeaders, CancellationToken ct)
    {
        using HttpResponseMessage response = await client.GetAsync(_pingUri, ct);
        string body = await response.Content.ReadAsStringAsync(ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("pong", body);

        if (expectSecurityHeaders)
        {
            Assert.True(response.Headers.Contains(KernSecurityHeadersMiddleware.ContentSecurityPolicyHeader));
            Assert.True(response.Headers.Contains("X-Content-Type-Options"));
        }
    }

    [GeneratedRegex(@"'nonce-([A-Za-z0-9+/=]{16,})'", RegexOptions.CultureInvariant)]
    private static partial Regex HeaderNonceRegex();

    [GeneratedRegex(@"<script nonce=""([A-Za-z0-9+/=]{16,})"">", RegexOptions.CultureInvariant)]
    private static partial Regex ScriptNonceRegex();
}
