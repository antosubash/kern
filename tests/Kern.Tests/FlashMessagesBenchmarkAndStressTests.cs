using System.Diagnostics;
using System.Globalization;
using System.Net;
using Kern.Core;
using Kern.Core.UI;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Tests;

public sealed class FlashMessagesBenchmarkAndStressTests
{
    private const int _warmupCycles = 250;
    private const int _measuredCycles = 3000;
    private static readonly Uri _pingUri = new("/api/ping", UriKind.Relative);
    private static readonly Uri _getUri = new("/flash/get", UriKind.Relative);

    [Fact]
    public async Task FlashCookieRoundTrip_OverheadBenchmark()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        IDataProtectionProvider sharedKeys = new EphemeralDataProtectionProvider();

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = builder =>
            {
                builder.WebHost.UseTestServer();
                builder.Services.AddSingleton(sharedKeys);
            },
        };
        options.Packages.Add(new KernUiPackage());
        options.Routes.Api = static api => api.MapGet("/ping", static () => "pong");
        options.Routes.Web = static web =>
        {
            web.MapPost("/flash/set", static (IKernFlash flash, HttpContext ctx) =>
            {
                string id = ctx.Request.Query["id"].ToString();
                flash.Success($"Saved-{id}");
                return Results.Redirect("/flash/get");
            });
            web.MapGet("/flash/get", static (IKernFlash flash) =>
            {
                IReadOnlyList<KernFlashMessage> msgs = flash.Consume();
                return msgs.Count == 0 ? Results.Text("EMPTY") : Results.Text(msgs[0].Text);
            });
        };

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);

        using HttpClient client = app.GetTestClient();
        string cookieName = new KernFlashOptions().CookieName;

        HotPathBenchmarkMetrics.BenchmarkResult baselineResult = await HotPathBenchmarkMetrics.MeasureAsync(
            "Baseline GET (/api/ping)",
            _warmupCycles,
            _measuredCycles,
            async _ =>
            {
                using HttpResponseMessage resp = await client.GetAsync(_pingUri, ct);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            });

        HotPathBenchmarkMetrics.BenchmarkResult flashResult = await HotPathBenchmarkMetrics.MeasureAsync(
            "Flash Set+Consume round-trip",
            _warmupCycles,
            _measuredCycles,
            async i =>
            {
                using HttpResponseMessage setResp = await client.PostAsync(new Uri($"/flash/set?id={i}", UriKind.Relative), content: null, ct);
                Assert.Equal(HttpStatusCode.Redirect, setResp.StatusCode);
                string cookieVal = ExtractCookieValue(setResp.Headers.GetValues("Set-Cookie").First(c => c.StartsWith($"{cookieName}=", StringComparison.Ordinal)), cookieName);

                using HttpRequestMessage getReq = new(HttpMethod.Get, _getUri);
                getReq.Headers.Add("Cookie", $"{cookieName}={cookieVal}");
                using HttpResponseMessage getResp = await client.SendAsync(getReq, ct);
                Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
                string body = await getResp.Content.ReadAsStringAsync(ct);
                Assert.Equal($"Saved-{i}", body);
            });

        // Direct in-process CookieKernFlash protect/unprotect benchmark.
        KernFlashOptions flashOpts = new();
        HotPathBenchmarkMetrics.BenchmarkResult directResult = await HotPathBenchmarkMetrics.MeasureAsync(
            "Direct CookieKernFlash protect+consume",
            _warmupCycles,
            _measuredCycles,
            i =>
            {
                DefaultHttpContext postCtx = new();
                CookieKernFlash writer = new(new HttpContextAccessor { HttpContext = postCtx }, sharedKeys, flashOpts);
                writer.Success($"Direct-{i}");
                string raw = ExtractCookieValue(postCtx.Response.Headers.SetCookie.ToString(), flashOpts.CookieName);

                DefaultHttpContext getCtx = new();
                getCtx.Request.Headers.Cookie = $"{flashOpts.CookieName}={raw}";
                CookieKernFlash reader = new(new HttpContextAccessor { HttpContext = getCtx }, sharedKeys, flashOpts);
                IReadOnlyList<KernFlashMessage> consumed = reader.Consume();
                Assert.Single(consumed);
                Assert.Equal($"Direct-{i}", consumed[0].Text);
                return ValueTask.CompletedTask;
            });

        HotPathBenchmarkMetrics.WriteResult(baselineResult);
        HotPathBenchmarkMetrics.WriteResult(flashResult);
        HotPathBenchmarkMetrics.WriteResult(directResult);

        await app.StopAsync(ct);
    }

    [Fact]
    public async Task ConcurrentFlashCycles_ZeroCrossRequestLeakageAndZeroTamperAcceptance()
    {
        const int workers = 32;
        const int cyclesPerWorker = 150;
        const int totalCycles = workers * cyclesPerWorker;
        CancellationToken ct = TestContext.Current.CancellationToken;

        IDataProtectionProvider sharedKeys = new EphemeralDataProtectionProvider();
        string cookieName = new KernFlashOptions().CookieName;

        // Two independent nodes sharing Data Protection keys (no sticky sessions, no shared DB).
        await using WebApplication nodeA = await StartFlashNodeAsync(sharedKeys, ct);
        await using WebApplication nodeB = await StartFlashNodeAsync(sharedKeys, ct);
        using HttpClient clientA = nodeA.GetTestClient();
        using HttpClient clientB = nodeB.GetTestClient();

        int leaks = 0;
        int tamperedAccepted = 0;
        int missingFlash = 0;
        double[] latenciesMs = new double[totalCycles];

        long totalStart = Stopwatch.GetTimestamp();

        Task[] tasks = new Task[workers];
        for (int w = 0; w < workers; w++)
        {
            int workerId = w;
            tasks[w] = Task.Run(async () =>
            {
                for (int c = 0; c < cyclesPerWorker; c++)
                {
                    int idx = (workerId * cyclesPerWorker) + c;
                    string expected = $"w{workerId}-c{c}-{Guid.NewGuid():N}";
                    bool tamper = (idx % 5) == 0;

                    long opStart = Stopwatch.GetTimestamp();

                    // Write on Node A.
                    using HttpResponseMessage setResp = await clientA.PostAsync(
                        new Uri($"/flash/set?id={expected}", UriKind.Relative),
                        content: null,
                        ct);
                    Assert.Equal(HttpStatusCode.Redirect, setResp.StatusCode);

                    string setCookie = setResp.Headers.GetValues("Set-Cookie")
                        .First(h => h.StartsWith($"{cookieName}=", StringComparison.Ordinal));
                    string cookieVal = ExtractCookieValue(setCookie, cookieName);

                    if (tamper)
                    {
                        // Mutate a character inside the protected payload and verify Node B rejects + clears it.
                        char flipped = cookieVal[cookieVal.Length / 2] == 'A' ? 'B' : 'A';
                        string tampered = string.Concat(
                            cookieVal.AsSpan(0, cookieVal.Length / 2),
                            [flipped],
                            cookieVal.AsSpan((cookieVal.Length / 2) + 1));

                        using HttpRequestMessage tamperReq = new(HttpMethod.Get, _getUri);
                        tamperReq.Headers.Add("Cookie", $"{cookieName}={tampered}");
                        using HttpResponseMessage tamperResp = await clientB.SendAsync(tamperReq, ct);
                        string tamperBody = await tamperResp.Content.ReadAsStringAsync(ct);
                        if (!string.Equals(tamperBody, "EMPTY", StringComparison.Ordinal))
                        {
                            Interlocked.Increment(ref tamperedAccepted);
                        }
                    }

                    // Consume valid cookie on Node B (cross-node).
                    using HttpRequestMessage getReq = new(HttpMethod.Get, _getUri);
                    getReq.Headers.Add("Cookie", $"{cookieName}={cookieVal}");
                    using HttpResponseMessage getResp = await clientB.SendAsync(getReq, ct);
                    string body = await getResp.Content.ReadAsStringAsync(ct);

                    latenciesMs[idx] = Stopwatch.GetElapsedTime(opStart).TotalMilliseconds;

                    if (!string.Equals(body, $"Saved-{expected}", StringComparison.Ordinal))
                    {
                        if (string.Equals(body, "EMPTY", StringComparison.Ordinal))
                        {
                            Interlocked.Increment(ref missingFlash);
                        }
                        else
                        {
                            Interlocked.Increment(ref leaks);
                        }
                    }

                    // Response must clear the cookie after single consume.
                    bool cleared = getResp.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? clearCookies)
                        && clearCookies.Any(h => h.StartsWith($"{cookieName}=;", StringComparison.Ordinal));
                    Assert.True(cleared);
                }
            }, ct);
        }

        await Task.WhenAll(tasks);
        TimeSpan totalElapsed = Stopwatch.GetElapsedTime(totalStart);

        await nodeA.StopAsync(ct);
        await nodeB.StopAsync(ct);

        Array.Sort(latenciesMs);
        double cps = totalCycles / Math.Max(totalElapsed.TotalSeconds, double.Epsilon);
        double p50 = latenciesMs[(int)Math.Ceiling(0.50 * totalCycles) - 1];
        double p95 = latenciesMs[(int)Math.Ceiling(0.95 * totalCycles) - 1];
        double p99 = latenciesMs[(int)Math.Ceiling(0.99 * totalCycles) - 1];

        HotPathBenchmarkMetrics.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Flash stress ({workers} workers x {cyclesPerWorker} cross-node cycles = {totalCycles}): {totalElapsed.TotalMilliseconds:F2} ms | {cps:F0} cycles/s | p50={p50:F2} ms p95={p95:F2} ms p99={p99:F2} ms | leaks={leaks} missing={missingFlash} tamperedAccepted={tamperedAccepted}"));

        Assert.Equal(0, leaks);
        Assert.Equal(0, missingFlash);
        Assert.Equal(0, tamperedAccepted);
    }

    private static async Task<WebApplication> StartFlashNodeAsync(IDataProtectionProvider sharedKeys, CancellationToken ct)
    {
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = builder =>
            {
                builder.WebHost.UseTestServer();
                builder.Services.AddSingleton(sharedKeys);
            },
        };
        options.Packages.Add(new KernUiPackage());
        options.Routes.Web = static web =>
        {
            web.MapPost("/flash/set", static (IKernFlash flash, HttpContext ctx) =>
            {
                string id = ctx.Request.Query["id"].ToString();
                flash.Success($"Saved-{id}");
                return Results.Redirect("/flash/get");
            });
            web.MapGet("/flash/get", static (IKernFlash flash) =>
            {
                IReadOnlyList<KernFlashMessage> msgs = flash.Consume();
                return msgs.Count == 0 ? Results.Text("EMPTY") : Results.Text(msgs[0].Text);
            });
        };

        WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);
        return app;
    }

    private static string ExtractCookieValue(string setCookieHeader, string cookieName)
    {
        string prefix = $"{cookieName}=";
        int start = setCookieHeader.IndexOf(prefix, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Cookie '{cookieName}' not found in '{setCookieHeader}'.");
        start += prefix.Length;
        int end = setCookieHeader.IndexOf(';', start, StringComparison.Ordinal);
        return end < 0 ? setCookieHeader[start..] : setCookieHeader[start..end];
    }
}
