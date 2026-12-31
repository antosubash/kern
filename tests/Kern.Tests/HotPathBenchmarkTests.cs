using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Kern.Auth;
using Kern.Auth.Stores;
using Kern.Cache;
using Kern.Cache.Stores;
using Kern.Core;
using Kern.Data.Testing;
using Kern.Playground.Bootstrap;
using Kern.Redis.Drivers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Tests;

public sealed class HotPathBenchmarkTests
{
    private const double _maxDefaultKernOverheadRatio = 10.0;
    private const double _maxPlaygroundOverheadRatio = 25.0;

    private static readonly Uri _pingUri = new("/api/ping", UriKind.Relative);
    private static readonly Uri _tokenPingUri = new("/api/token-ping", UriKind.Relative);
    private static readonly string[] _readScopes = ["tasks:read"];
    private static readonly byte[] _sampleTicketBytes = CreateSampleBytes(512);
    private static readonly byte[] _sampleCacheBytes = CreateSampleBytes(256);

    [Fact]
    public async Task PlainPingRequest_RawVsKernAppVsFullPlayground()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int warmup, int iterations) = HotPathBenchmarkMetrics.GetCounts();

        WebApplicationBuilder rawBuilder = WebApplication.CreateBuilder([]);
        rawBuilder.WebHost.UseTestServer();
        await using WebApplication rawApp = rawBuilder.Build();
        rawApp.MapGet("/api/ping", static () => "pong");
        await rawApp.StartAsync(ct);

        KernOptions defaultOptions = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        defaultOptions.Routes.Api = static api => api.MapGet("/ping", static () => "pong");
        await using WebApplication defaultApp = KernApp.Build([], defaultOptions);
        await defaultApp.StartAsync(ct);

        KernOptions playgroundOptions = AppOptions.Create();
        playgroundOptions.EnableStaticAssets = false;
        Action<WebApplicationBuilder>? existingConfigureBuilder = playgroundOptions.ConfigureBuilder;
        playgroundOptions.ConfigureBuilder = builder =>
        {
            existingConfigureBuilder?.Invoke(builder);
            builder.WebHost.UseTestServer();
        };
        await using WebApplication playgroundApp = KernApp.Build([], playgroundOptions);
        await playgroundApp.StartAsync(ct);

        using HttpClient rawClient = rawApp.GetTestClient();
        using HttpClient defaultClient = defaultApp.GetTestClient();
        using HttpClient playgroundClient = playgroundApp.GetTestClient();

        HotPathBenchmarkMetrics.BenchmarkResult raw = await HotPathBenchmarkMetrics.MeasureAsync(
            "Plain GET /api/ping [Raw Minimal API]",
            warmup,
            iterations,
            _ => SendAndVerifyPingAsync(rawClient, _pingUri, ct));

        HotPathBenchmarkMetrics.BenchmarkResult kernDefault = await HotPathBenchmarkMetrics.MeasureAsync(
            "Plain GET /api/ping [KernApp default]",
            warmup,
            iterations,
            _ => SendAndVerifyPingAsync(defaultClient, _pingUri, ct));

        HotPathBenchmarkMetrics.BenchmarkResult playground = await HotPathBenchmarkMetrics.MeasureAsync(
            "Plain GET /api/ping [Full Kern.Playground]",
            warmup,
            iterations,
            _ => SendAndVerifyPingAsync(playgroundClient, _pingUri, ct));

        double defaultRatio = kernDefault.TotalMs / raw.TotalMs;
        double playgroundRatio = playground.TotalMs / raw.TotalMs;

        HotPathBenchmarkMetrics.WriteResult(raw);
        HotPathBenchmarkMetrics.WriteResult(kernDefault);
        HotPathBenchmarkMetrics.WriteResult(playground);
        HotPathBenchmarkMetrics.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Overhead ratios vs Raw: KernApp={defaultRatio:F2}x, Playground={playgroundRatio:F2}x"));

        await playgroundApp.StopAsync(ct);
        await defaultApp.StopAsync(ct);
        await rawApp.StopAsync(ct);

        Assert.True(
            defaultRatio < _maxDefaultKernOverheadRatio,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Expected KernApp overhead < {_maxDefaultKernOverheadRatio:F1}x raw, got {defaultRatio:F2}x."));
        Assert.True(
            playgroundRatio < _maxPlaygroundOverheadRatio,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Expected full Playground overhead < {_maxPlaygroundOverheadRatio:F1}x raw, got {playgroundRatio:F2}x."));
    }

    [Fact]
    public async Task ApiTokenAuth_FirstRequestVsThrottledHit_InMemoryAndPostgres()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int warmup, int iterations) = HotPathBenchmarkMetrics.GetCounts();

        await BenchmarkApiTokenAuthAsync("InMemory", postgresConnectionString: null, warmup, iterations, ct);

        string? pgAdminUrl = HotPathBenchmarkMetrics.GetPostgresConnectionString();
        if (pgAdminUrl is null)
        {
            HotPathBenchmarkMetrics.WriteSkip("API Token Auth [PostgreSQL]", HotPathBenchmarkMetrics.PostgresUrlEnvVar);
            return;
        }

        await using KernPostgresTestDatabase database = await HotPathBenchmarkMetrics.CreatePostgresDatabaseAsync(pgAdminUrl, ct);
        await BenchmarkApiTokenAuthAsync("PostgreSQL", database.ConnectionString, warmup, iterations, ct);
    }

    [Fact]
    public async Task AuthSessionLookup_InMemoryVsPostgresVsRedis()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int warmup, int iterations) = HotPathBenchmarkMetrics.GetCounts();
        string keyHash = ComputeSha256Hex("kern-bench-session-key");
        DateTimeOffset expiresAt = TimeProvider.System.GetUtcNow().AddHours(2);

        InMemoryAuthSessionStore inMemory = new(TimeProvider.System);
        await inMemory.EnsureSchemaAsync(ct);
        await inMemory.CreateAsync(Guid.CreateVersion7(), keyHash, "bench-user", _sampleTicketBytes, expiresAt, ct);
        await RunSessionLookupBenchAsync("InMemory", inMemory, keyHash, warmup, iterations, ct);

        string? pgAdminUrl = HotPathBenchmarkMetrics.GetPostgresConnectionString();
        if (pgAdminUrl is not null)
        {
            await using KernPostgresTestDatabase database = await HotPathBenchmarkMetrics.CreatePostgresDatabaseAsync(pgAdminUrl, ct);
            await using PostgresAuthSessionStore postgres = new(database.ConnectionString, TimeProvider.System, useClientClock: false);
            await postgres.EnsureSchemaAsync(ct);
            await postgres.CreateAsync(Guid.CreateVersion7(), keyHash, "bench-user", _sampleTicketBytes, expiresAt, ct);
            await RunSessionLookupBenchAsync("PostgreSQL", postgres, keyHash, warmup, iterations, ct);
        }
        else
        {
            HotPathBenchmarkMetrics.WriteSkip("Auth Session Lookup [PostgreSQL]", HotPathBenchmarkMetrics.PostgresUrlEnvVar);
        }

        string? redisUrl = HotPathBenchmarkMetrics.GetRedisConnectionString();
        if (redisUrl is not null)
        {
            await using RedisAuthSessionStore redis = new(
                redisUrl,
                TimeProvider.System,
                HotPathBenchmarkMetrics.CreateRedisPrefix("auth"),
                useClientClock: false);
            Guid sessionId = Guid.CreateVersion7();
            try
            {
                await redis.EnsureSchemaAsync(ct);
                await redis.CreateAsync(sessionId, keyHash, "bench-user", _sampleTicketBytes, expiresAt, ct);
                await RunSessionLookupBenchAsync("Redis", redis, keyHash, warmup, iterations, ct);
            }
            finally
            {
                _ = await redis.RevokeByIdAsync(sessionId, ct);
                _ = await redis.PruneExpiredAsync(ct);
            }
        }
        else
        {
            HotPathBenchmarkMetrics.WriteSkip("Auth Session Lookup [Redis]", HotPathBenchmarkMetrics.RedisUrlEnvVar);
        }
    }

    [Fact]
    public async Task HybridCacheL2Hit_InMemoryVsPostgresVsRedis()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int warmup, int iterations) = HotPathBenchmarkMetrics.GetCounts();
        KernCacheOptions cacheOptions = new()
        {
            KeyPrefix = "bench",
            DefaultExpiration = TimeSpan.FromMinutes(10),
            DefaultLocalCacheExpiration = TimeSpan.FromSeconds(5),
        };

        InMemoryCacheStore inMemory = new(cacheOptions, TimeProvider.System);
        await RunCacheBenchAsync("InMemory", inMemory, warmup, iterations, ct);

        string? pgAdminUrl = HotPathBenchmarkMetrics.GetPostgresConnectionString();
        if (pgAdminUrl is not null)
        {
            await using KernPostgresTestDatabase database = await HotPathBenchmarkMetrics.CreatePostgresDatabaseAsync(pgAdminUrl, ct);
            await using PostgresCacheStore postgres = new(database.ConnectionString, cacheOptions, TimeProvider.System, useClientClock: false);
            await RunCacheBenchAsync("PostgreSQL", postgres, warmup, iterations, ct);
        }
        else
        {
            HotPathBenchmarkMetrics.WriteSkip("HybridCache L2 Hit [PostgreSQL]", HotPathBenchmarkMetrics.PostgresUrlEnvVar);
        }

        string? redisUrl = HotPathBenchmarkMetrics.GetRedisConnectionString();
        if (redisUrl is not null)
        {
            await using RedisCacheStore redis = new(
                redisUrl,
                cacheOptions,
                TimeProvider.System,
                HotPathBenchmarkMetrics.CreateRedisPrefix("cache"),
                useClientClock: false);
            try
            {
                await RunCacheBenchAsync("Redis", redis, warmup, iterations, ct);
            }
            finally
            {
                _ = await redis.ClearAsync(ct);
            }
        }
        else
        {
            HotPathBenchmarkMetrics.WriteSkip("HybridCache L2 Hit [Redis]", HotPathBenchmarkMetrics.RedisUrlEnvVar);
        }
    }

    private static async Task BenchmarkApiTokenAuthAsync(
        string driverLabel,
        string? postgresConnectionString,
        int warmup,
        int iterations,
        CancellationToken ct)
    {
        KernOptions kernOptions = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };
        kernOptions.Packages.Add(new KernAuthPackage(auth =>
        {
            auth.ApplicationName = "Kern.Bench";
            auth.PostgresConnectionString = postgresConnectionString;
        }));
        kernOptions.Routes.Api = static api => api
            .MapGet("/token-ping", static () => Results.Text("ok"))
            .RequireAuthorization();

        await using WebApplication app = KernApp.Build([], kernOptions);
        await app.StartAsync(ct);

        using HttpClient client = app.GetTestClient();
        IKernApiTokenManager tokenManager = app.Services.GetRequiredService<IKernApiTokenManager>();

        int totalFirstUseTokens = warmup + iterations;
        AuthenticationHeaderValue[] firstUseHeaders = new AuthenticationHeaderValue[totalFirstUseTokens];
        for (int i = 0; i < totalFirstUseTokens; i++)
        {
            IssuedApiToken issued = await tokenManager.CreateTokenAsync(
                "bench-user",
                $"bench-first-{i}",
                _readScopes,
                TimeSpan.FromHours(1),
                ct);
            firstUseHeaders[i] = new AuthenticationHeaderValue("Bearer", issued.PlaintextToken);
        }

        IssuedApiToken steadyToken = await tokenManager.CreateTokenAsync(
            "bench-user",
            "bench-steady",
            _readScopes,
            TimeSpan.FromHours(1),
            ct);
        AuthenticationHeaderValue steadyHeader = new("Bearer", steadyToken.PlaintextToken);

        HotPathBenchmarkMetrics.BenchmarkResult firstUse = await HotPathBenchmarkMetrics.MeasureAsync(
            $"API Token Auth [{driverLabel}] first-use (writes last_used_at)",
            warmup,
            iterations,
            index => SendAuthorizedPingAsync(client, firstUseHeaders[index], ct));

        HotPathBenchmarkMetrics.BenchmarkResult steadyState = await HotPathBenchmarkMetrics.MeasureAsync(
            $"API Token Auth [{driverLabel}] steady-state (throttled read)",
            warmup,
            iterations,
            _ => SendAuthorizedPingAsync(client, steadyHeader, ct));

        HotPathBenchmarkMetrics.WriteResult(firstUse);
        HotPathBenchmarkMetrics.WriteResult(steadyState);
        HotPathBenchmarkMetrics.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"API Token Auth [{driverLabel}] first-use / steady-state ratio: {firstUse.TotalMs / steadyState.TotalMs:F2}x"));

        await app.StopAsync(ct);
    }

    private static async Task RunSessionLookupBenchAsync(
        string driverLabel,
        IAuthSessionStore store,
        string keyHash,
        int warmup,
        int iterations,
        CancellationToken ct)
    {
        HotPathBenchmarkMetrics.BenchmarkResult result = await HotPathBenchmarkMetrics.MeasureAsync(
            $"Auth Session Lookup [{driverLabel}]",
            warmup,
            iterations,
            async _ =>
            {
                AuthSessionRecord? record = await store.GetActiveByKeyHashAsync(keyHash, ct);
                Assert.NotNull(record);
            });

        HotPathBenchmarkMetrics.WriteResult(result);
    }

    private static async Task RunCacheBenchAsync(
        string driverLabel,
        IKernCacheStore store,
        int warmup,
        int iterations,
        CancellationToken ct)
    {
        await store.EnsureSchemaAsync(ct);
        const string rawKey = "bench-raw-item";
        const string hybridKey = "bench-hybrid-item";
        await store.SetAsync(
            rawKey,
            _sampleCacheBytes,
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10) },
            ct);

        ServiceCollection services = new();
        services.AddSingleton<IDistributedCache>(store);
        services.AddHybridCache();
        await using ServiceProvider provider = services.BuildServiceProvider();
        HybridCache hybridCache = provider.GetRequiredService<HybridCache>();

        BenchCachePayload expected = new(42, "kern-benchmark-payload", _readScopes);
        HybridCacheEntryOptions seedOptions = new() { Expiration = TimeSpan.FromMinutes(10) };
        HybridCacheEntryOptions l2OnlyOptions = new()
        {
            Flags = HybridCacheEntryFlags.DisableLocalCacheRead
                | HybridCacheEntryFlags.DisableLocalCacheWrite
                | HybridCacheEntryFlags.DisableDistributedCacheWrite,
        };

        await hybridCache.SetAsync(hybridKey, expected, seedOptions, cancellationToken: ct);
        await WaitForHybridL2Async(hybridCache, hybridKey, l2OnlyOptions, ct);

        HotPathBenchmarkMetrics.BenchmarkResult rawResult = await HotPathBenchmarkMetrics.MeasureAsync(
            $"Cache L2 Store GetAsync [{driverLabel}]",
            warmup,
            iterations,
            async _ =>
            {
                byte[]? bytes = await store.GetAsync(rawKey, ct);
                Assert.NotNull(bytes);
            });

        HotPathBenchmarkMetrics.BenchmarkResult hybridResult = await HotPathBenchmarkMetrics.MeasureAsync(
            $"HybridCache L2 Hit [{driverLabel}]",
            warmup,
            iterations,
            async _ =>
            {
                BenchCachePayload payload = await hybridCache.GetOrCreateAsync<BenchCachePayload>(
                    hybridKey,
                    static _ => throw new InvalidOperationException("Expected L2 cache hit without invoking factory."),
                    l2OnlyOptions,
                    cancellationToken: ct);
                Assert.Equal(42, payload.Id);
            });

        HotPathBenchmarkMetrics.WriteResult(rawResult);
        HotPathBenchmarkMetrics.WriteResult(hybridResult);
    }

    private static async ValueTask SendAndVerifyPingAsync(HttpClient client, Uri uri, CancellationToken ct)
    {
        using HttpResponseMessage response = await client.GetAsync(uri, ct);
        string body = await response.Content.ReadAsStringAsync(ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("pong", body);
    }

    private static async ValueTask SendAuthorizedPingAsync(
        HttpClient client,
        AuthenticationHeaderValue authHeader,
        CancellationToken ct)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, _tokenPingUri);
        request.Headers.Authorization = authHeader;
        using HttpResponseMessage response = await client.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task WaitForHybridL2Async(
        HybridCache hybridCache,
        string key,
        HybridCacheEntryOptions l2OnlyOptions,
        CancellationToken ct)
    {
        // HybridCache writes to L2 asynchronously; wait until it is observable before timing L2 hits.
        for (int attempt = 0; attempt < 100; attempt++)
        {
            bool found = true;
            _ = await hybridCache.GetOrCreateAsync(
                key,
                _ =>
                {
                    found = false;
                    return ValueTask.FromResult(new BenchCachePayload(0, "miss", []));
                },
                l2OnlyOptions,
                cancellationToken: ct);

            if (found)
            {
                return;
            }

            await Task.Delay(20, ct);
        }

        throw new TimeoutException($"Timed out waiting for HybridCache key '{key}' to persist to L2.");
    }

    private static string ComputeSha256Hex(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static byte[] CreateSampleBytes(int length)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(i % 251);
        }

        return bytes;
    }

    private sealed record BenchCachePayload(int Id, string Label, IReadOnlyList<string> Scopes);
}
