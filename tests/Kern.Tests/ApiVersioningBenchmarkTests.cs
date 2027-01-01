using System.Globalization;
using System.Net;
using Kern.Core;
using Kern.Core.OpenApi;
using Kern.Core.Routing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;

namespace Kern.Tests;

public sealed class ApiVersioningBenchmarkTests
{
    private readonly ITestOutputHelper _output;

    public ApiVersioningBenchmarkTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task MapApiVersion_PlainVsVersionedVsDeprecated_StaysWithinOverheadBudget()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int warmup, int iterations) = HotPathBenchmarkMetrics.GetCounts();

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        options.Routes.Api = endpoints =>
        {
            endpoints.MapGet("/plain", static () => Results.Ok("ok")).WithName("bench.plain");

            RouteGroupBuilder v2 = endpoints.MapApiVersion("v2");
            v2.MapGet("/ping", static () => Results.Ok("ok")).WithName("bench.v2.ping");

            RouteGroupBuilder v1 = endpoints.MapApiVersion("v1", static v =>
            {
                v.IsDeprecated = true;
                v.SunsetAt = new DateTimeOffset(2027, 6, 1, 0, 0, 0, TimeSpan.Zero);
                v.SuccessorLink = "/api/v2/ping";
            });
            v1.MapGet("/ping", static () => Results.Ok("ok")).WithName("bench.v1.ping");
        };

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();

        HotPathBenchmarkMetrics.BenchmarkResult plain = await HotPathBenchmarkMetrics.MeasureAsync(
            "API GET /api/plain (unversioned)",
            warmup,
            iterations,
            async _ =>
            {
                using HttpResponseMessage resp = await client.GetAsync(new Uri("/api/plain", UriKind.Relative), ct);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            });

        HotPathBenchmarkMetrics.BenchmarkResult v2Result = await HotPathBenchmarkMetrics.MeasureAsync(
            "API GET /api/v2/ping (MapApiVersion)",
            warmup,
            iterations,
            async _ =>
            {
                using HttpResponseMessage resp = await client.GetAsync(new Uri("/api/v2/ping", UriKind.Relative), ct);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            });

        HotPathBenchmarkMetrics.BenchmarkResult v1Deprecated = await HotPathBenchmarkMetrics.MeasureAsync(
            "API GET /api/v1/ping (deprecated + RFC 8594)",
            warmup,
            iterations,
            async _ =>
            {
                using HttpResponseMessage resp = await client.GetAsync(new Uri("/api/v1/ping", UriKind.Relative), ct);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            });

        double v2Ratio = v2Result.TotalMs / Math.Max(0.01, plain.TotalMs);
        double v1Ratio = v1Deprecated.TotalMs / Math.Max(0.01, plain.TotalMs);

        _output.WriteLine(plain.Format());
        _output.WriteLine(v2Result.Format());
        _output.WriteLine(v1Deprecated.Format());
        _output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Versioned overhead ratios vs plain: v2={v2Ratio:F2}x, v1(deprecated)={v1Ratio:F2}x"));

        Assert.True(v2Ratio < 5.0, $"Expected v2 versioned route overhead < 5.0x plain, actual {v2Ratio:F2}x.");
        Assert.True(v1Ratio < 5.0, $"Expected deprecated v1 route overhead < 5.0x plain, actual {v1Ratio:F2}x.");
    }

    [Fact]
    public async Task MultiDocOpenApi_FailsClosedInProductionForAllDocuments()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernOptions options = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder =>
            {
                builder.Environment.EnvironmentName = Environments.Production;
                builder.WebHost.UseTestServer();
            },
        };
        options.Packages.Add(new KernOpenApiPackage(static openApi =>
        {
            openApi.DocumentName = "v1";
            openApi.ApiVersion = "v1";
            openApi.AddDocument("v2", static v2 => v2.ApiVersion = "v2");
        }));

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();

        using HttpResponseMessage v1Resp = await client.GetAsync(new Uri("/openapi/v1.json", UriKind.Relative), ct);
        using HttpResponseMessage v2Resp = await client.GetAsync(new Uri("/openapi/v2.json", UriKind.Relative), ct);

        Assert.Equal(HttpStatusCode.NotFound, v1Resp.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, v2Resp.StatusCode);
    }
}
