using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Kern.Auth;
using Kern.Cache;
using Kern.Core;
using Kern.Core.Diagnostics;
using Kern.RateLimiting;
using Kern.Realtime;
using Kern.Redis;
using Kern.Redis.Drivers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using StackExchange.Redis;

namespace Kern.Tests;

public sealed class RedisValidationAndPackageTests
{
    private const string _secretPassword = "super-secret-redis-password-98765";
    private const string _dummyPostgresUrl = "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly byte[] _binaryPayload = [0x00, 0xFF, 0x80, 0xFE, 0x01, 0x7F];
    private static readonly byte[] _emptyPayload = [];

    [Fact]
    public void Validator_AggregatesAllErrorsAndNeverLeaksSecrets()
    {
        KernRedisOptions options = new()
        {
            ConnectionString = $",password={_secretPassword}",
            KeyPrefix = "Bad::Prefix:",
            MaxRealtimePayloadBytes = 10,
        };

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernRedisValidator.Validate(options));

        Assert.True(ex.Errors.Count >= 3, $"Expected >= 3 aggregated errors, got {ex.Errors.Count}.");
        Assert.DoesNotContain(_secretPassword, ex.Message, StringComparison.Ordinal);
        foreach (string error in ex.Errors)
        {
            Assert.DoesNotContain(_secretPassword, error, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(",password=super-secret-redis-password-98765")]
    [InlineData("127.0.0.1:notaport,password=super-secret-redis-password-98765")]
    public void Validator_RejectsBadConnectionStringsWithoutEchoingInput(string? connectionString)
    {
        KernRedisOptions options = new()
        {
            ConnectionString = connectionString,
        };

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernRedisValidator.Validate(options));
        Assert.NotEmpty(ex.Errors);
        Assert.DoesNotContain(_secretPassword, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("notaport", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("UpperCase")]
    [InlineData("trailing:")]
    [InlineData("double::colon")]
    [InlineData("1starts-with-digit")]
    public void Validator_RejectsInvalidKeyPrefixes(string prefix)
    {
        KernRedisOptions options = new()
        {
            ConnectionString = "127.0.0.1:6379",
            KeyPrefix = prefix,
        };

        _ = Assert.Throws<KernStartupException>(() => KernRedisValidator.Validate(options));
    }

    [Fact]
    public void Validator_RejectsTooLongKeyPrefixAndInvalidPayloadBounds()
    {
        KernRedisOptions tooLongAndTooSmall = new()
        {
            ConnectionString = "127.0.0.1:6379",
            KeyPrefix = new string('a', KernRedisValidator.MaxKeyPrefixLength + 1),
            MaxRealtimePayloadBytes = KernRedisValidator.MinRealtimePayloadBytes - 1,
        };

        KernStartupException exSmall = Assert.Throws<KernStartupException>(
            () => KernRedisValidator.Validate(tooLongAndTooSmall));
        Assert.Equal(2, exSmall.Errors.Count);

        KernRedisOptions tooLarge = new()
        {
            ConnectionString = "127.0.0.1:6379",
            MaxRealtimePayloadBytes = KernRedisValidator.MaxRealtimePayloadBytes + 1,
        };

        _ = Assert.Throws<KernStartupException>(() => KernRedisValidator.Validate(tooLarge));
    }

    [Fact]
    public void Validator_RejectsBothMultiplexerAndFactory_AndInvalidConnectionStringWhenMultiplexerProvided()
    {
        string redisUrl = GetRedisConnectionStringOrSkip();
        using ConnectionMultiplexer mux = ConnectionMultiplexer.Connect(redisUrl);

        KernRedisOptions bothSet = new()
        {
            ConnectionMultiplexer = mux,
            ConnectionMultiplexerFactory = _ => mux,
            ConnectionString = $",password={_secretPassword}",
        };

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernRedisValidator.Validate(bothSet));
        Assert.Equal(2, ex.Errors.Count);
        Assert.DoesNotContain(_secretPassword, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KernRedisPackage_ReplacesAllFourDrivers_RegardlessOfRegistrationOrder(bool redisFirst)
    {
        string redisUrl = GetRedisConnectionStringOrSkip();
        CancellationToken ct = TestContext.Current.CancellationToken;
        string prefix = $"t{Guid.NewGuid():N}";

        KernOptions kernOptions = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };

        KernRedisPackage redisPackage = new(redis =>
        {
            redis.ConnectionString = redisUrl;
            redis.KeyPrefix = prefix;
        });

        IKernPackage[] subsystemPackages =
        [
            new KernRealtimePackage(static rt => rt.PostgresConnectionString = _dummyPostgresUrl),
            new KernCachePackage(static cache => cache.PostgresConnectionString = _dummyPostgresUrl),
            new KernRateLimitingPackage(static rl => rl.PostgresConnectionString = _dummyPostgresUrl),
            new KernAuthPackage(static auth => auth.PostgresConnectionString = _dummyPostgresUrl),
        ];

        if (redisFirst)
        {
            kernOptions.Packages.Add(redisPackage);
        }

        foreach (IKernPackage package in subsystemPackages)
        {
            kernOptions.Packages.Add(package);
        }

        if (!redisFirst)
        {
            kernOptions.Packages.Add(redisPackage);
        }

        await using WebApplication app = KernApp.Build([], kernOptions);
        await app.StartAsync(ct);

        Assert.IsType<RedisRealtimeBackplane>(app.Services.GetRequiredService<IRealtimeBackplane>());
        IKernCacheStore cacheStore = app.Services.GetRequiredService<IKernCacheStore>();
        IDistributedCache distributedCache = app.Services.GetRequiredService<IDistributedCache>();
        Assert.IsType<RedisCacheStore>(cacheStore);
        Assert.Same(cacheStore, distributedCache);
        Assert.IsType<RedisRateLimitStore>(app.Services.GetRequiredService<IRateLimitStore>());
        Assert.IsType<RedisAuthSessionStore>(app.Services.GetRequiredService<IAuthSessionStore>());

        HealthCheckService healthChecks = app.Services.GetRequiredService<HealthCheckService>();
        HealthReport report = await healthChecks.CheckHealthAsync(ct);
        Assert.True(report.Entries.ContainsKey("kern_redis"));
        Assert.Equal(HealthStatus.Healthy, report.Entries["kern_redis"].Status);

        await app.StopAsync(ct);
    }

    [Fact]
    public async Task KernRedisPackage_SelectiveFlags_LeaveDisabledSubsystemsAlone()
    {
        string redisUrl = GetRedisConnectionStringOrSkip();
        CancellationToken ct = TestContext.Current.CancellationToken;

        KernOptions kernOptions = new()
        {
            EnableStaticAssets = false,
            ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
        };

        kernOptions.Packages.Add(new KernRealtimePackage());
        kernOptions.Packages.Add(new KernCachePackage());
        kernOptions.Packages.Add(new KernRateLimitingPackage());
        kernOptions.Packages.Add(new KernAuthPackage());
        kernOptions.Packages.Add(new KernRedisPackage(redis =>
        {
            redis.ConnectionString = redisUrl;
            redis.KeyPrefix = $"t{Guid.NewGuid():N}";
            redis.UseRealtime = false;
            redis.UseCache = true;
            redis.UseRateLimiting = false;
            redis.UseAuthSessions = false;
        }));

        await using WebApplication app = KernApp.Build([], kernOptions);
        await app.StartAsync(ct);

        Assert.IsNotType<RedisRealtimeBackplane>(app.Services.GetRequiredService<IRealtimeBackplane>());
        Assert.IsType<RedisCacheStore>(app.Services.GetRequiredService<IKernCacheStore>());
        Assert.IsNotType<RedisRateLimitStore>(app.Services.GetRequiredService<IRateLimitStore>());
        Assert.IsNotType<RedisAuthSessionStore>(app.Services.GetRequiredService<IAuthSessionStore>());

        await app.StopAsync(ct);
    }

    [Fact]
    public async Task HealthCheck_UnreachableRedis_ReturnsRedactedUnhealthy()
    {
        ConfigurationOptions unreachableConfig = ConfigurationOptions.Parse(
            $"127.0.0.1:1,abortConnect=false,connectTimeout=100,syncTimeout=100,asyncTimeout=100,password={_secretPassword}");
        await using ConnectionMultiplexer unreachable = await ConnectionMultiplexer.ConnectAsync(unreachableConfig);

        KernRedisHealthCheck healthCheck = new(unreachable);
        HealthCheckResult result = await healthCheck.CheckHealthAsync(
            new HealthCheckContext(),
            TestContext.Current.CancellationToken);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.NotNull(result.Description);
        Assert.DoesNotContain(_secretPassword, result.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("127.0.0.1:1", result.Description, StringComparison.Ordinal);
        Assert.Null(result.Exception);
    }

    [Fact]
    public async Task MultiplexerOwnership_CallerOwnedSurvivesDiDisposal_DiOwnedIsDisposed()
    {
        string redisUrl = GetRedisConnectionStringOrSkip();

        ConnectionMultiplexer callerOwned = await ConnectionMultiplexer.ConnectAsync(redisUrl);
        try
        {
            ServiceCollection callerServices = new();
            callerServices.AddLogging();
            callerServices.AddKernRedis(redis =>
            {
                redis.ConnectionMultiplexer = callerOwned;
                redis.KeyPrefix = $"t{Guid.NewGuid():N}";
            });

            await using (ServiceProvider sp = callerServices.BuildServiceProvider())
            {
                Assert.Same(callerOwned, sp.GetRequiredService<IConnectionMultiplexer>());
            }

            Assert.True(callerOwned.IsConnected);
            _ = await callerOwned.GetDatabase().PingAsync();
        }
        finally
        {
            await callerOwned.DisposeAsync();
        }

        IConnectionMultiplexer? diOwned = null;
        ServiceCollection diServices = new();
        diServices.AddLogging();
        diServices.AddKernRedis(redis =>
        {
            redis.ConnectionString = redisUrl;
            redis.KeyPrefix = $"t{Guid.NewGuid():N}";
        });

        await using (ServiceProvider sp = diServices.BuildServiceProvider())
        {
            diOwned = sp.GetRequiredService<IConnectionMultiplexer>();
            Assert.True(diOwned.IsConnected);
        }

        Assert.NotNull(diOwned);
        Assert.False(diOwned.IsConnected);
    }

    [Fact]
    public async Task MultiNodeHybridCache_TwoNodesShareRedisL2AndInvalidate()
    {
        string redisUrl = GetRedisConnectionStringOrSkip();
        CancellationToken ct = TestContext.Current.CancellationToken;
        string prefix = $"t{Guid.NewGuid():N}";

        ServiceCollection servicesA = new();
        servicesA.AddLogging();
        servicesA.AddKernCache(options =>
        {
            options.DefaultLocalCacheExpiration = TimeSpan.FromMilliseconds(50);
            options.DefaultExpiration = TimeSpan.FromMinutes(2);
            options.KeyPrefix = "multinode";
        });
        servicesA.AddKernRedis(redis =>
        {
            redis.ConnectionString = redisUrl;
            redis.KeyPrefix = prefix;
        });

        ServiceCollection servicesB = new();
        servicesB.AddLogging();
        servicesB.AddKernCache(options =>
        {
            options.DefaultLocalCacheExpiration = TimeSpan.FromMilliseconds(50);
            options.DefaultExpiration = TimeSpan.FromMinutes(2);
            options.KeyPrefix = "multinode";
        });
        servicesB.AddKernRedis(redis =>
        {
            redis.ConnectionString = redisUrl;
            redis.KeyPrefix = prefix;
        });

        await using ServiceProvider nodeA = servicesA.BuildServiceProvider();
        await using ServiceProvider nodeB = servicesB.BuildServiceProvider();

        IKernCacheStore storeB = nodeB.GetRequiredService<IKernCacheStore>();
        HybridCache hybridCacheA = nodeA.GetRequiredService<HybridCache>();
        HybridCache hybridCacheB = nodeB.GetRequiredService<HybridCache>();

        int factoryCallsA = 0;
        int factoryCallsB = 0;

        string fromA = await hybridCacheA.GetOrCreateAsync(
            "shared-key",
            _ =>
            {
                Interlocked.Increment(ref factoryCallsA);
                return ValueTask.FromResult("value-from-redis-a");
            },
            cancellationToken: ct);

        Assert.Equal("value-from-redis-a", fromA);
        Assert.Equal(1, factoryCallsA);

        bool persistedToL2 = false;
        for (int attempt = 0; attempt < 100; attempt++)
        {
            if (await storeB.CountActiveAsync(ct) >= 1)
            {
                persistedToL2 = true;
                break;
            }

            await Task.Delay(20, ct);
        }

        Assert.True(persistedToL2, "Expected Node A's HybridCache entry to persist to shared Redis L2.");

        string fromB = await hybridCacheB.GetOrCreateAsync(
            "shared-key",
            _ =>
            {
                Interlocked.Increment(ref factoryCallsB);
                return ValueTask.FromResult("unexpected-value-from-node-b");
            },
            cancellationToken: ct);

        Assert.Equal("value-from-redis-a", fromB);
        Assert.Equal(0, factoryCallsB);

        await hybridCacheB.RemoveAsync("shared-key", ct);
        await Task.Delay(TimeSpan.FromMilliseconds(150), ct);

        string refreshedOnA = await hybridCacheA.GetOrCreateAsync(
            "shared-key",
            _ =>
            {
                Interlocked.Increment(ref factoryCallsA);
                return ValueTask.FromResult("fresh-value-after-remove");
            },
            cancellationToken: ct);

        Assert.Equal("fresh-value-after-remove", refreshedOnA);
        Assert.Equal(2, factoryCallsA);
    }

    [Fact]
    public async Task RedisDrivers_ServerClockBinaryPayloadsAndRedactedTelemetry()
    {
        string redisUrl = GetRedisConnectionStringOrSkip();
        CancellationToken ct = TestContext.Current.CancellationToken;
        string prefix = $"t{Guid.NewGuid():N}";
        const string secretCacheKey = "tenant:secret-user-42:token";
        const string secretPartitionKey = "user:secret-ip:203.0.113.99";

        ConcurrentQueue<string> capturedTagValues = new();
        using ActivityListener activityListener = new()
        {
            ShouldListenTo = static source =>
                string.Equals(source.Name, KernDiagnostics.CacheName, StringComparison.Ordinal)
                || string.Equals(source.Name, KernDiagnostics.RateLimitingName, StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                foreach (KeyValuePair<string, object?> tag in activity.TagObjects)
                {
                    if (tag.Value is not null)
                    {
                        capturedTagValues.Enqueue(tag.Value.ToString() ?? string.Empty);
                    }
                }
            },
        };
        ActivitySource.AddActivityListener(activityListener);

        using MeterListener meterListener = new();
        meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if (string.Equals(instrument.Name, "kern.cache.operations", StringComparison.Ordinal)
                || string.Equals(instrument.Name, "kern.ratelimit.decisions", StringComparison.Ordinal))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Value is not null)
                {
                    capturedTagValues.Enqueue(tag.Value.ToString() ?? string.Empty);
                }
            }
        });
        meterListener.Start();

        await using RedisCacheStore cacheStore = new(
            redisUrl,
            new KernCacheOptions { DefaultExpiration = TimeSpan.FromMinutes(1) },
            TimeProvider.System,
            prefix,
            useClientClock: false);

        await cacheStore.SetAsync(secretCacheKey, _binaryPayload, new DistributedCacheEntryOptions(), ct);
        Assert.Equal(_binaryPayload, await cacheStore.GetAsync(secretCacheKey, ct));

        await cacheStore.SetAsync("empty-key", _emptyPayload, new DistributedCacheEntryOptions(), ct);
        byte[]? emptyRead = await cacheStore.GetAsync("empty-key", ct);
        Assert.NotNull(emptyRead);
        Assert.Empty(emptyRead);

        await using RedisRateLimitStore rateLimitStore = new(
            redisUrl,
            TimeProvider.System,
            prefix,
            useClientClock: false);

        RateLimitAcquireResult rl = await rateLimitStore.TryAcquireFixedWindowAsync(
            secretPartitionKey,
            permitLimit: 2,
            window: TimeSpan.FromMinutes(1),
            cancellationToken: ct);
        Assert.True(rl.Acquired);
        Assert.Equal(1, rl.CurrentCount);

        await using RedisAuthSessionStore authStore = new(
            redisUrl,
            TimeProvider.System,
            prefix,
            useClientClock: false);

        Guid sid = Guid.CreateVersion7();
        DateTimeOffset expiresAt = TimeProvider.System.GetUtcNow().AddMinutes(5);
        await authStore.CreateAsync(sid, "hash-real-clock", "user-real-clock", _binaryPayload, expiresAt, ct);
        AuthSessionRecord? session = await authStore.GetActiveByKeyHashAsync("hash-real-clock", ct);
        Assert.NotNull(session);
        Assert.Equal(_binaryPayload, session.TicketBytes);

        // Verify neither cache keys nor partition keys leak into telemetry tags (Rule 14).
        Assert.Contains("redis", capturedTagValues);
        Assert.DoesNotContain(capturedTagValues, static v => v.Contains("secret-user-42", StringComparison.Ordinal));
        Assert.DoesNotContain(capturedTagValues, static v => v.Contains("203.0.113.99", StringComparison.Ordinal));

        // Clean up test keys explicitly.
        _ = await cacheStore.ClearAsync(ct);
        _ = await rateLimitStore.ResetPartitionAsync(secretPartitionKey, ct);
        _ = await authStore.RevokeByIdAsync(sid, ct);
        _ = await authStore.PruneExpiredAsync(ct);
    }

    private static string GetRedisConnectionStringOrSkip()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_REDIS_URL");
        Assert.SkipWhen(
            string.IsNullOrWhiteSpace(configured),
            "KERN_TEST_REDIS_URL is not set; skipping Redis package/validation test.");
        return configured!;
    }
}
