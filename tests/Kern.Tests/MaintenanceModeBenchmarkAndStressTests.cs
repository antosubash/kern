using System.Diagnostics;
using System.Globalization;
using System.Net;
using Kern.Core;
using Kern.Core.Maintenance;
using Kern.Data.Maintenance;
using Kern.Data.Testing;
using Kern.Redis.Drivers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace Kern.Tests;

public sealed class MaintenanceModeBenchmarkAndStressTests
{
    private const string _bypassSecret = "kern-maint-stress-secret-2026";
    private const int _warmupRequests = 300;
    private const int _measuredRequests = 3000;
    private static readonly Uri _pingUri = new("/api/ping", UriKind.Relative);
    private static readonly Uri _healthUri = new("/up", UriKind.Relative);
    private static readonly Uri _readyUri = new("/ready", UriKind.Relative);

    [Fact]
    public async Task MaintenanceMiddleware_HotPathOverheadBenchmark()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        WebApplicationBuilder rawBuilder = WebApplication.CreateBuilder([]);
        rawBuilder.WebHost.UseTestServer();
        await using WebApplication rawApp = rawBuilder.Build();
        rawApp.MapGet("/api/ping", static () => "pong");
        await rawApp.StartAsync(ct);

        InMemoryMaintenanceStore store = new(TimeProvider.System);
        using KernMaintenanceService service = new(store, new KernMaintenanceOptions(), TimeProvider.System);
        IDataProtectionProvider dp = new EphemeralDataProtectionProvider();

        KernOptions options = new()
        {
            EnableStaticAssets = false,
            HealthPath = "/up",
            ConfigureBuilder = builder =>
            {
                builder.WebHost.UseTestServer();
                builder.Services.AddSingleton(dp);
                builder.Services.AddSingleton<IMaintenanceStore>(store);
                builder.Services.AddSingleton<IKernMaintenanceService>(service);
                builder.Services.AddSingleton(new KernMaintenanceOptions());
            },
            ConfigureMiddleware = static app => app.UseMiddleware<KernMaintenanceMiddleware>(),
        };
        options.Routes.Api = static api => api.MapGet("/ping", static () => "pong");

        await using WebApplication app = KernApp.Build([], options);
        await app.StartAsync(ct);

        using HttpClient rawClient = rawApp.GetTestClient();
        using HttpClient client = app.GetTestClient();

        HotPathBenchmarkMetrics.BenchmarkResult rawResult = await HotPathBenchmarkMetrics.MeasureAsync(
            "Raw Minimal API (/api/ping)",
            _warmupRequests,
            _measuredRequests,
            async _ =>
            {
                using HttpResponseMessage resp = await rawClient.GetAsync(_pingUri, ct);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            });

        HotPathBenchmarkMetrics.BenchmarkResult inactiveResult = await HotPathBenchmarkMetrics.MeasureAsync(
            "Maintenance INACTIVE fast-path",
            _warmupRequests,
            _measuredRequests,
            async _ =>
            {
                using HttpResponseMessage resp = await client.GetAsync(_pingUri, ct);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            });

        _ = await service.EnableAsync(new MaintenanceEnableRequest(RetryAfterSeconds: 60, Message: "Scheduled maintenance", BypassSecret: _bypassSecret), ct);

        HotPathBenchmarkMetrics.BenchmarkResult active503Result = await HotPathBenchmarkMetrics.MeasureAsync(
            "Maintenance ACTIVE (503 Problem+JSON)",
            _warmupRequests,
            _measuredRequests,
            async _ =>
            {
                using HttpResponseMessage resp = await client.GetAsync(_pingUri, ct);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
            });

        HotPathBenchmarkMetrics.BenchmarkResult bypassResult = await HotPathBenchmarkMetrics.MeasureAsync(
            "Maintenance ACTIVE (bypass header)",
            _warmupRequests,
            _measuredRequests,
            async _ =>
            {
                using HttpRequestMessage req = new(HttpMethod.Get, _pingUri);
                req.Headers.Add(KernMaintenanceOptions.DefaultBypassHeaderName, _bypassSecret);
                using HttpResponseMessage resp = await client.SendAsync(req, ct);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            });

        _ = await service.DisableAsync(ct);
        double inactiveRatio = inactiveResult.TotalMs / Math.Max(rawResult.TotalMs, 0.001);

        HotPathBenchmarkMetrics.WriteResult(rawResult);
        HotPathBenchmarkMetrics.WriteResult(inactiveResult);
        HotPathBenchmarkMetrics.WriteResult(active503Result);
        HotPathBenchmarkMetrics.WriteResult(bypassResult);
        HotPathBenchmarkMetrics.WriteLine(
            string.Create(CultureInfo.InvariantCulture, $"Maintenance inactive/raw ratio: {inactiveRatio:F2}x"));

        await app.StopAsync(ct);
        await rawApp.StopAsync(ct);
    }

    [Fact]
    public async Task MultiNodeToggleAndBypassStress_PostgresAndRedis()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        string? pgAdminUrl = HotPathBenchmarkMetrics.GetPostgresConnectionString();
        if (pgAdminUrl is not null)
        {
            await using KernPostgresTestDatabase database = await HotPathBenchmarkMetrics.CreatePostgresDatabaseAsync(pgAdminUrl, ct);
            await using PostgresMaintenanceStore pgStore = new(database.ConnectionString, TimeProvider.System, useClientClock: false);
            await pgStore.EnsureSchemaAsync(ct);
            await RunMultiNodeStressAsync("PostgreSQL", pgStore, ct);
        }
        else
        {
            HotPathBenchmarkMetrics.WriteSkip("Maintenance Stress [PostgreSQL]", HotPathBenchmarkMetrics.PostgresUrlEnvVar);
        }

        string? redisUrl = HotPathBenchmarkMetrics.GetRedisConnectionString();
        if (redisUrl is not null)
        {
            await using ConnectionMultiplexer mux = await ConnectionMultiplexer.ConnectAsync(redisUrl);
            string prefix = HotPathBenchmarkMetrics.CreateRedisPrefix("maint");
            await using RedisMaintenanceStore redisStore = new(mux, TimeProvider.System, prefix, useClientClock: false);
            await redisStore.EnsureSchemaAsync(ct);
            await RunMultiNodeStressAsync("Redis", redisStore, ct);
        }
        else
        {
            HotPathBenchmarkMetrics.WriteSkip("Maintenance Stress [Redis]", HotPathBenchmarkMetrics.RedisUrlEnvVar);
        }
    }

    private static async Task RunMultiNodeStressAsync(string driverLabel, IMaintenanceStore store, CancellationToken ct)
    {
        const int workers = 32;
        const int iterationsPerWorker = 60;
        const int totalOps = workers * iterationsPerWorker;

        // Zero TTL forces live reads against PostgreSQL/Redis across nodes during concurrent toggling.
        KernMaintenanceOptions maintOptions = new() { CacheTtl = TimeSpan.Zero };
        using KernMaintenanceService service = new(store, maintOptions, TimeProvider.System);
        IDataProtectionProvider dp = new EphemeralDataProtectionProvider();

        KernOptions appOptions = new()
        {
            EnableStaticAssets = false,
            HealthPath = "/up",
            ConfigureBuilder = builder =>
            {
                builder.WebHost.UseTestServer();
                builder.Services.AddSingleton(dp);
                builder.Services.AddSingleton(store);
                builder.Services.AddSingleton<IKernMaintenanceService>(service);
                builder.Services.AddSingleton(maintOptions);
            },
            ConfigureMiddleware = static app => app.UseMiddleware<KernMaintenanceMiddleware>(),
            Routes =
            {
                Web = static web => web.MapGet("/ready", static () => Results.Text("ready")),
                Api = static api => api.MapGet("/ping", static () => "pong"),
            },
        };

        await using WebApplication app = KernApp.Build([], appOptions);
        await app.StartAsync(ct);
        using HttpClient client = app.GetTestClient();

        // Start in ACTIVE maintenance mode so initial requests verify 503 + Retry-After.
        _ = await service.EnableAsync(new MaintenanceEnableRequest(RetryAfterSeconds: 45, Message: "Cluster stress", BypassSecret: _bypassSecret), ct);

        using CancellationTokenSource toggleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int toggles = 0;
        Task toggler = Task.Run(async () =>
        {
            bool enableNext = false;
            while (!toggleCts.IsCancellationRequested)
            {
                try
                {
                    if (enableNext)
                    {
                        _ = await service.EnableAsync(
                            new MaintenanceEnableRequest(RetryAfterSeconds: 45, Message: "Cluster stress", BypassSecret: _bypassSecret),
                            toggleCts.Token);
                    }
                    else
                    {
                        _ = await service.DisableAsync(toggleCts.Token);
                    }

                    enableNext = !enableNext;
                    Interlocked.Increment(ref toggles);
                    await Task.Delay(5, toggleCts.Token);
                }
                catch (OperationCanceledException) when (toggleCts.IsCancellationRequested)
                {
                    break;
                }
            }
        }, ct);

        int okNormal = 0;
        int unavailable503 = 0;
        int badRetryAfter = 0;
        int probeFailures = 0;
        int bypassFailures = 0;

        long totalStart = Stopwatch.GetTimestamp();

        Task[] workerTasks = new Task[workers];
        for (int w = 0; w < workers; w++)
        {
            int workerId = w;
            workerTasks[w] = Task.Run(async () =>
            {
                for (int i = 0; i < iterationsPerWorker; i++)
                {
                    int kind = (workerId + i) % 4;
                    if (kind == 0)
                    {
                        using HttpResponseMessage resp = await client.GetAsync(_healthUri, ct);
                        if (resp.StatusCode != HttpStatusCode.OK)
                        {
                            Interlocked.Increment(ref probeFailures);
                        }
                    }
                    else if (kind == 1)
                    {
                        using HttpResponseMessage resp = await client.GetAsync(_readyUri, ct);
                        if (resp.StatusCode != HttpStatusCode.OK)
                        {
                            Interlocked.Increment(ref probeFailures);
                        }
                    }
                    else if (kind == 2)
                    {
                        using HttpRequestMessage req = new(HttpMethod.Get, _pingUri);
                        req.Headers.Add(KernMaintenanceOptions.DefaultBypassHeaderName, _bypassSecret);
                        using HttpResponseMessage resp = await client.SendAsync(req, ct);
                        if (resp.StatusCode != HttpStatusCode.OK)
                        {
                            Interlocked.Increment(ref bypassFailures);
                        }
                    }
                    else
                    {
                        using HttpResponseMessage resp = await client.GetAsync(_pingUri, ct);
                        if (resp.StatusCode == HttpStatusCode.OK)
                        {
                            Interlocked.Increment(ref okNormal);
                        }
                        else if (resp.StatusCode == HttpStatusCode.ServiceUnavailable)
                        {
                            Interlocked.Increment(ref unavailable503);
                            if (resp.Headers.RetryAfter?.Delta is null)
                            {
                                Interlocked.Increment(ref badRetryAfter);
                            }
                        }
                        else
                        {
                            Assert.Fail($"Unexpected status code {resp.StatusCode} on /api/ping.");
                        }
                    }
                }
            }, ct);
        }

        await Task.WhenAll(workerTasks);
        await toggleCts.CancelAsync();
        await toggler;

        // Clean recovery check: once disabled, normal routes return 200 OK.
        _ = await service.DisableAsync(ct);
        using HttpResponseMessage recovered = await client.GetAsync(_pingUri, ct);
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);

        TimeSpan elapsed = Stopwatch.GetElapsedTime(totalStart);
        await app.StopAsync(ct);

        HotPathBenchmarkMetrics.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Maintenance stress [{driverLabel}]: {totalOps} ops ({workers} workers x {iterationsPerWorker}) in {elapsed.TotalMilliseconds:F2} ms ({totalOps / Math.Max(elapsed.TotalSeconds, double.Epsilon):F0} ops/s) | toggles={toggles} ok={okNormal} s503={unavailable503} probeFail={probeFailures} bypassFail={bypassFailures} badRetryAfter={badRetryAfter}"));

        Assert.Equal(0, probeFailures);
        Assert.Equal(0, bypassFailures);
        Assert.Equal(0, badRetryAfter);
        Assert.True(toggles > 0);
    }
}
