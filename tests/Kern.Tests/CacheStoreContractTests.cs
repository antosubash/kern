using Kern.Cache;
using Kern.Cache.Stores;
using Kern.Data.Testing;
using Kern.Redis.Drivers;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class CacheStoreContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _memoryStore = "memory";
    private const string _postgresStore = "postgres";
    private const string _redisStore = "redis";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly byte[] _valueV1 = [1, 2, 3, 4];
    private static readonly byte[] _valueV2 = [5, 6, 7, 8, 9];
    private static readonly byte[] _syncValueV1 = [10, 20, 30];
    private static readonly byte[] _syncValueV2 = [40, 50];
    private static readonly byte[] _copiedExpected = [7, 8, 9, 10];
    private static readonly string[] _invalidKeys = ["", "   "];

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task SetAndGet_AsyncAndSync_RoundTripsAndOverwrites(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, CreateDefaultOptions(), ct);
        IKernCacheStore store = harness.Store;
        Assert.Equal(storeKind, store.DriverName);

        Assert.Null(await store.GetAsync("missing-async", ct));
#pragma warning disable CA1849 // Deliberately exercises the synchronous IDistributedCache contract.
        Assert.Null(store.Get("missing-sync"));
#pragma warning restore CA1849

        DistributedCacheEntryOptions entryOptions = new();
        await store.SetAsync("k-async", _valueV1, entryOptions, ct);
        Assert.Equal(_valueV1, await store.GetAsync("k-async", ct));

        await store.SetAsync("k-async", _valueV2, entryOptions, ct);
        Assert.Equal(_valueV2, await store.GetAsync("k-async", ct));

#pragma warning disable CA1849 // Deliberately exercises the synchronous IDistributedCache contract.
        store.Set("k-sync", _syncValueV1, entryOptions);
        Assert.Equal(_syncValueV1, store.Get("k-sync"));

        store.Set("k-sync", _syncValueV2, entryOptions);
        Assert.Equal(_syncValueV2, store.Get("k-sync"));
#pragma warning restore CA1849

        byte[] mutableInput = [7, 8, 9, 10];
        await store.SetAsync("k-copy", mutableInput, entryOptions, ct);
        mutableInput[0] = 99;

        byte[]? firstRead = await store.GetAsync("k-copy", ct);
        Assert.NotNull(firstRead);
        Assert.Equal((byte)7, firstRead[0]);
        firstRead[1] = 88;

        Assert.Equal(_copiedExpected, await store.GetAsync("k-copy", ct));
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task Expiration_DefaultAbsoluteRelativeAndSlidingClamped(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernCacheOptions cacheOptions = CreateDefaultOptions();
        cacheOptions.DefaultExpiration = TimeSpan.FromMinutes(10);

        await using StoreHarness harness = await CreateStoreAsync(storeKind, cacheOptions, ct);
        IKernCacheStore store = harness.Store;

        await store.SetAsync("k-default", _valueV1, new DistributedCacheEntryOptions(), ct);
        await store.SetAsync(
            "k-abs",
            _valueV1,
            new DistributedCacheEntryOptions { AbsoluteExpiration = _fixedNow.AddMinutes(5) },
            ct);
        await store.SetAsync(
            "k-rel",
            _valueV1,
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(3) },
            ct);
        await store.SetAsync(
            "k-slide-clamped",
            _valueV1,
            new DistributedCacheEntryOptions
            {
                SlidingExpiration = TimeSpan.FromMinutes(4),
                AbsoluteExpiration = _fixedNow.AddMinutes(7),
            },
            ct);

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(3));
        Assert.Null(await store.GetAsync("k-rel", ct));
        Assert.NotNull(await store.GetAsync("k-abs", ct));
        Assert.NotNull(await store.GetAsync("k-default", ct));
        // Reading sliding entry at T+3m refreshes its window to min(T+7m, T+7m) = T+7m.
        Assert.NotNull(await store.GetAsync("k-slide-clamped", ct));

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(2)); // T+5m
        Assert.Null(await store.GetAsync("k-abs", ct));
        // Refreshing at T+5m must clamp to AbsoluteExpiration (T+7m), not T+9m.
        Assert.NotNull(await store.GetAsync("k-slide-clamped", ct));

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(2)); // T+7m
        Assert.Null(await store.GetAsync("k-slide-clamped", ct));
        Assert.NotNull(await store.GetAsync("k-default", ct));

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(3)); // T+10m
        Assert.Null(await store.GetAsync("k-default", ct));
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task Refresh_ExtendsSlidingEntryWithoutReturningValue(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, CreateDefaultOptions(), ct);
        IKernCacheStore store = harness.Store;

        DistributedCacheEntryOptions slidingOptions = new()
        {
            SlidingExpiration = TimeSpan.FromMinutes(4),
            AbsoluteExpiration = _fixedNow.AddMinutes(10),
        };

        await store.SetAsync("k-refresh-async", _valueV1, slidingOptions, ct);
#pragma warning disable CA1849 // Deliberately exercises the synchronous IDistributedCache contract.
        store.Set("k-refresh-sync", _valueV2, slidingOptions);

        // Missing key refresh must be a no-op.
        await store.RefreshAsync("k-missing", ct);
        store.Refresh("k-missing");

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(3)); // T+3m
        await store.RefreshAsync("k-refresh-async", ct);
        store.Refresh("k-refresh-sync");

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(3)); // T+6m (past original T+4m window)
        Assert.Equal(_valueV1, await store.GetAsync("k-refresh-async", ct));
        Assert.Equal(_valueV2, store.Get("k-refresh-sync"));

        // Advance past the clamped T+10m absolute cap.
        harness.TimeProvider.Advance(TimeSpan.FromMinutes(4)); // T+10m
        Assert.Null(await store.GetAsync("k-refresh-async", ct));
        Assert.Null(store.Get("k-refresh-sync"));
#pragma warning restore CA1849
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task Remove_DeletesExistingAndIsNoOpForMissing(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, CreateDefaultOptions(), ct);
        IKernCacheStore store = harness.Store;

        await store.RemoveAsync("missing-async", ct);
#pragma warning disable CA1849 // Deliberately exercises the synchronous IDistributedCache contract.
        store.Remove("missing-sync");

        DistributedCacheEntryOptions entryOptions = new();
        await store.SetAsync("rm-async", _valueV1, entryOptions, ct);
        store.Set("rm-sync", _valueV2, entryOptions);

        await store.RemoveAsync("rm-async", ct);
        store.Remove("rm-sync");

        Assert.Null(await store.GetAsync("rm-async", ct));
        Assert.Null(store.Get("rm-sync"));
        Assert.Equal(0L, await store.CountActiveAsync(ct));

        // Removing again is a safe no-op.
        await store.RemoveAsync("rm-async", ct);
        store.Remove("rm-sync");
#pragma warning restore CA1849
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task CountPruneAndClear_AreScopedByKeyPrefix(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);

        KernCacheOptions alphaOptions = CreateDefaultOptions();
        alphaOptions.KeyPrefix = "alpha";
        KernCacheOptions betaOptions = CreateDefaultOptions();
        betaOptions.KeyPrefix = "beta";

        KernPostgresTestDatabase? database = null;
        IAsyncDisposable? alphaDisposable = null;
        IAsyncDisposable? betaDisposable = null;
        IKernCacheStore alpha;
        IKernCacheStore beta;

        if (string.Equals(storeKind, _memoryStore, StringComparison.Ordinal))
        {
            alpha = new InMemoryCacheStore(alphaOptions, timeProvider);
            beta = new InMemoryCacheStore(betaOptions, timeProvider);
        }
        else if (string.Equals(storeKind, _postgresStore, StringComparison.Ordinal))
        {
            database = await KernPostgresTestDatabase.CreateAsync(GetAdminConnectionString(), cancellationToken: ct);
            PostgresCacheStore pgAlpha = new(database.ConnectionString, alphaOptions, timeProvider, useClientClock: true);
            PostgresCacheStore pgBeta = new(database.ConnectionString, betaOptions, timeProvider, useClientClock: true);
            await pgAlpha.EnsureSchemaAsync(ct);
            await pgBeta.EnsureSchemaAsync(ct);
            alpha = pgAlpha;
            beta = pgBeta;
            alphaDisposable = pgAlpha;
            betaDisposable = pgBeta;
        }
        else if (string.Equals(storeKind, _redisStore, StringComparison.Ordinal))
        {
            string redisUrl = GetRedisConnectionStringOrSkip();
            string prefix = $"t{Guid.NewGuid():N}";
            RedisCacheStore rAlpha = new(redisUrl, alphaOptions, timeProvider, prefix, useClientClock: true);
            RedisCacheStore rBeta = new(redisUrl, betaOptions, timeProvider, prefix, useClientClock: true);
            alpha = rAlpha;
            beta = rBeta;
            alphaDisposable = rAlpha;
            betaDisposable = rBeta;
        }
        else
        {
            throw new ArgumentOutOfRangeException(nameof(storeKind), storeKind, "Unknown cache store kind.");
        }

        try
        {
            DistributedCacheEntryOptions activeOptions = new() { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10) };
            DistributedCacheEntryOptions shortOptions = new() { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1) };

            await alpha.SetAsync("item-1", _valueV1, activeOptions, ct);
            await alpha.SetAsync("item-exp", _valueV1, shortOptions, ct);
            await beta.SetAsync("item-1", _valueV2, activeOptions, ct);
            await beta.SetAsync("item-exp", _valueV2, shortOptions, ct);

            Assert.Equal(2L, await alpha.CountActiveAsync(ct));
            Assert.Equal(2L, await beta.CountActiveAsync(ct));

            timeProvider.Advance(TimeSpan.FromMinutes(2));
            Assert.Equal(1L, await alpha.CountActiveAsync(ct));
            Assert.Equal(1L, await beta.CountActiveAsync(ct));

            Assert.Equal(1, await alpha.PruneExpiredAsync(ct));
            Assert.Equal(0, await alpha.PruneExpiredAsync(ct));
            Assert.Equal(1, await beta.PruneExpiredAsync(ct));

            Assert.Equal(1, await alpha.ClearAsync(ct));
            Assert.Equal(0L, await alpha.CountActiveAsync(ct));
            Assert.Null(await alpha.GetAsync("item-1", ct));

            Assert.Equal(1L, await beta.CountActiveAsync(ct));
            Assert.Equal(_valueV2, await beta.GetAsync("item-1", ct));
        }
        finally
        {
            if (alphaDisposable is not null)
            {
                await alphaDisposable.DisposeAsync();
            }

            if (betaDisposable is not null)
            {
                await betaDisposable.DisposeAsync();
            }

            if (database is not null)
            {
                await database.DisposeAsync();
            }
        }
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task BadInput_RejectsInvalidKeysAndOversizedPayload(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        KernCacheOptions options = CreateDefaultOptions();
        options.MaximumKeyLength = 16;
        options.MaximumPayloadBytes = 1024;

        await using StoreHarness harness = await CreateStoreAsync(storeKind, options, ct);
        IKernCacheStore store = harness.Store;
        DistributedCacheEntryOptions entryOptions = new();

        Assert.Throws<ArgumentException>(() => store.Get(null!));
        Assert.Throws<ArgumentException>(() => store.Set(null!, _valueV1, entryOptions));
        Assert.Throws<ArgumentException>(() => store.Refresh(null!));
        Assert.Throws<ArgumentException>(() => store.Remove(null!));

        foreach (string badKey in _invalidKeys)
        {
            Assert.Throws<ArgumentException>(() => store.Get(badKey));
            await Assert.ThrowsAsync<ArgumentException>(() => store.GetAsync(badKey, ct));
            Assert.Throws<ArgumentException>(() => store.Set(badKey, _valueV1, entryOptions));
            await Assert.ThrowsAsync<ArgumentException>(() => store.SetAsync(badKey, _valueV1, entryOptions, ct));
            Assert.Throws<ArgumentException>(() => store.Refresh(badKey));
            await Assert.ThrowsAsync<ArgumentException>(() => store.RefreshAsync(badKey, ct));
            Assert.Throws<ArgumentException>(() => store.Remove(badKey));
            await Assert.ThrowsAsync<ArgumentException>(() => store.RemoveAsync(badKey, ct));
        }

        string tooLongKey = "secret-key-longer-than-sixteen";
        ArgumentException longKeyEx = Assert.Throws<ArgumentException>(() => store.Set(tooLongKey, _valueV1, entryOptions));
        Assert.DoesNotContain(tooLongKey, longKeyEx.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ArgumentException>(() => store.SetAsync(tooLongKey, _valueV1, entryOptions, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.GetAsync(tooLongKey, ct));

        Assert.Throws<ArgumentNullException>(() => store.Set("valid-key", null!, entryOptions));
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.SetAsync("valid-key", null!, entryOptions, ct));

        byte[] oversized = new byte[1025];
        Assert.Throws<ArgumentException>(() => store.Set("valid-key", oversized, entryOptions));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SetAsync("valid-key", oversized, entryOptions, ct));
    }

    [Fact]
    public async Task MultiNodeHybridCache_TwoNodesSharePostgresL2AndInvalidate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: ct);

        ServiceCollection servicesA = new();
        servicesA.AddKernCache(options =>
        {
            options.PostgresConnectionString = database.ConnectionString;
            options.DefaultLocalCacheExpiration = TimeSpan.FromMilliseconds(50);
            options.DefaultExpiration = TimeSpan.FromMinutes(2);
            options.KeyPrefix = "multinode";
        });

        ServiceCollection servicesB = new();
        servicesB.AddKernCache(options =>
        {
            options.PostgresConnectionString = database.ConnectionString;
            options.DefaultLocalCacheExpiration = TimeSpan.FromMilliseconds(50);
            options.DefaultExpiration = TimeSpan.FromMinutes(2);
            options.KeyPrefix = "multinode";
        });

        await using ServiceProvider nodeA = servicesA.BuildServiceProvider();
        await using ServiceProvider nodeB = servicesB.BuildServiceProvider();

        IKernCacheStore storeA = nodeA.GetRequiredService<IKernCacheStore>();
        IKernCacheStore storeB = nodeB.GetRequiredService<IKernCacheStore>();
        await storeA.EnsureSchemaAsync(ct);

        HybridCache hybridCacheA = nodeA.GetRequiredService<HybridCache>();
        HybridCache hybridCacheB = nodeB.GetRequiredService<HybridCache>();

        int factoryCallsA = 0;
        int factoryCallsB = 0;

        string fromA = await hybridCacheA.GetOrCreateAsync(
            "shared-key",
            _ =>
            {
                Interlocked.Increment(ref factoryCallsA);
                return ValueTask.FromResult("value-from-node-a");
            },
            cancellationToken: ct);

        Assert.Equal("value-from-node-a", fromA);
        Assert.Equal(1, factoryCallsA);

        // HybridCache writes to L2 asynchronously in the background; wait until Node B can observe the entry.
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

        Assert.True(persistedToL2, "Expected Node A's HybridCache entry to persist to shared PostgreSQL L2.");

        string fromB = await hybridCacheB.GetOrCreateAsync(
            "shared-key",
            _ =>
            {
                Interlocked.Increment(ref factoryCallsB);
                return ValueTask.FromResult("unexpected-value-from-node-b");
            },
            cancellationToken: ct);

        Assert.Equal("value-from-node-a", fromB);
        Assert.Equal(0, factoryCallsB);

        await hybridCacheB.RemoveAsync("shared-key", ct);

        // Wait past node A's 50ms L1 local cache expiration so it reloads from shared PostgreSQL L2.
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

    private static KernCacheOptions CreateDefaultOptions() => new()
    {
        DefaultExpiration = TimeSpan.FromMinutes(5),
        DefaultLocalCacheExpiration = TimeSpan.FromSeconds(5),
        MaximumPayloadBytes = 1024 * 1024,
        MaximumKeyLength = 512,
    };

    private static async Task<StoreHarness> CreateStoreAsync(
        string storeKind,
        KernCacheOptions options,
        CancellationToken ct)
    {
        FakeTimeProvider timeProvider = new(_fixedNow);

        if (string.Equals(storeKind, _memoryStore, StringComparison.Ordinal))
        {
            InMemoryCacheStore inMemory = new(options, timeProvider);
            await inMemory.EnsureSchemaAsync(ct);
            return new StoreHarness(inMemory, timeProvider, null, null);
        }

        if (string.Equals(storeKind, _postgresStore, StringComparison.Ordinal))
        {
            KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
                GetAdminConnectionString(),
                cancellationToken: ct);
            PostgresCacheStore postgres = new(database.ConnectionString, options, timeProvider, useClientClock: true);
            await postgres.EnsureSchemaAsync(ct);
            return new StoreHarness(postgres, timeProvider, postgres, database);
        }

        if (string.Equals(storeKind, _redisStore, StringComparison.Ordinal))
        {
            string redisUrl = GetRedisConnectionStringOrSkip();
            RedisCacheStore redis = new(redisUrl, options, timeProvider, $"t{Guid.NewGuid():N}", useClientClock: true);
            await redis.EnsureSchemaAsync(ct);
            return new StoreHarness(redis, timeProvider, redis, null);
        }

        throw new ArgumentOutOfRangeException(nameof(storeKind), storeKind, "Unknown cache store kind.");
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }

    private static string GetRedisConnectionStringOrSkip()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_REDIS_URL");
        Assert.SkipWhen(
            string.IsNullOrWhiteSpace(configured),
            "KERN_TEST_REDIS_URL is not set; skipping Redis cache store contract test.");
        return configured!;
    }

    private sealed class StoreHarness(
        IKernCacheStore store,
        FakeTimeProvider timeProvider,
        IAsyncDisposable? storeDisposable,
        IAsyncDisposable? databaseDisposable) : IAsyncDisposable
    {
        public IKernCacheStore Store { get; } = store;

        public FakeTimeProvider TimeProvider { get; } = timeProvider;

        public async ValueTask DisposeAsync()
        {
            if (storeDisposable is not null)
            {
                await storeDisposable.DisposeAsync();
            }

            if (databaseDisposable is not null)
            {
                await databaseDisposable.DisposeAsync();
            }
        }
    }
}
