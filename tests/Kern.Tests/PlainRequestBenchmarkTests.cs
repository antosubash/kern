using System.Diagnostics;
using System.Globalization;
using System.Net;
using Kern.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;

namespace Kern.Tests;

public sealed class PlainRequestBenchmarkTests
{
    private const int _warmupRequests = 200;
    private const int _measuredRequests = 1000;
    private const double _maxAllowedOverheadRatio = 10.0;
    private static readonly Uri _pingUri = new("/api/ping", UriKind.Relative);

    [Fact]
    public async Task PlainPingRequest_OverheadVersusRawMinimalApiIsBounded()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;

        WebApplicationBuilder rawBuilder = WebApplication.CreateBuilder([]);
        rawBuilder.WebHost.UseTestServer();
        await using WebApplication rawApp = rawBuilder.Build();
        rawApp.MapGet("/api/ping", static () => "pong");
        await rawApp.StartAsync(cancellationToken);

        // Disable static assets only because Kern.Tests uses Microsoft.NET.Sdk without a static web assets manifest.
        KernOptions kernOptions = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        kernOptions.Routes.Api = static api => api.MapGet("/ping", static () => "pong");
        await using WebApplication kernApp = KernApp.Build([], kernOptions);
        await kernApp.StartAsync(cancellationToken);

        using HttpClient rawClient = rawApp.GetTestClient();
        using HttpClient kernClient = kernApp.GetTestClient();

        TimeSpan rawElapsed = await MeasurePingLoopAsync(rawClient, cancellationToken);
        TimeSpan kernElapsed = await MeasurePingLoopAsync(kernClient, cancellationToken);

        double rawMs = Math.Max(rawElapsed.TotalMilliseconds, 0.001);
        double kernMs = Math.Max(kernElapsed.TotalMilliseconds, 0.001);
        double rawRps = _measuredRequests / Math.Max(rawElapsed.TotalSeconds, double.Epsilon);
        double kernRps = _measuredRequests / Math.Max(kernElapsed.TotalSeconds, double.Epsilon);
        double overheadRatio = kernMs / rawMs;

        TestContext.Current.TestOutputHelper?.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Raw Minimal API: {_measuredRequests} req in {rawMs:F2} ms ({rawRps:F0} RPS)"));
        TestContext.Current.TestOutputHelper?.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"KernApp default: {_measuredRequests} req in {kernMs:F2} ms ({kernRps:F0} RPS)"));
        TestContext.Current.TestOutputHelper?.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Overhead ratio (Kern / Raw): {overheadRatio:F2}x"));

        await kernApp.StopAsync(cancellationToken);
        await rawApp.StopAsync(cancellationToken);

        Assert.True(
            overheadRatio < _maxAllowedOverheadRatio,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Expected Kern overhead < {_maxAllowedOverheadRatio:F1}x raw Minimal API, got {overheadRatio:F2}x (raw: {rawMs:F2} ms, kern: {kernMs:F2} ms)."));
    }

    private static async Task<TimeSpan> MeasurePingLoopAsync(
        HttpClient client,
        CancellationToken cancellationToken)
    {
        for (int index = 0; index < _warmupRequests; index++)
        {
            await SendAndVerifyPingAsync(client, cancellationToken);
        }

        Stopwatch stopwatch = Stopwatch.StartNew();
        for (int index = 0; index < _measuredRequests; index++)
        {
            await SendAndVerifyPingAsync(client, cancellationToken);
        }

        stopwatch.Stop();
        return stopwatch.Elapsed;
    }

    private static async Task SendAndVerifyPingAsync(
        HttpClient client,
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await client.GetAsync(_pingUri, cancellationToken);
        string body = await response.Content.ReadAsStringAsync(cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("pong", body);
    }
}
