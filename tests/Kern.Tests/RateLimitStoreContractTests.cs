using Kern.Data.Testing;
using Kern.RateLimiting;
using Kern.RateLimiting.Stores;
using Kern.Redis.Drivers;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class RateLimitStoreContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _memoryStore = "memory";
    private const string _postgresStore = "postgres";
    private const string _redisStore = "redis";
    private const int _maxPartitionKeyLength = 256;

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task FixedWindow_AllowsUpToLimitRejectsBeyondAndResetsNextWindow(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IRateLimitStore store = harness.Store;
        Assert.Equal(storeKind, store.DriverName);

        TimeSpan window = TimeSpan.FromMinutes(1);
        const string key = "strict:ip:198.51.100.10";

        RateLimitAcquireResult first = await store.TryAcquireFixedWindowAsync(key, permitLimit: 2, window, cancellationToken: ct);
        Assert.True(first.Acquired);
        Assert.Equal(1, first.CurrentCount);
        Assert.Equal(2, first.PermitLimit);
        Assert.Equal(TimeSpan.Zero, first.RetryAfter);

        RateLimitAcquireResult second = await store.TryAcquireFixedWindowAsync(key, permitLimit: 2, window, cancellationToken: ct);
        Assert.True(second.Acquired);
        Assert.Equal(2, second.CurrentCount);
        Assert.Equal(2, second.PermitLimit);
        Assert.Equal(TimeSpan.Zero, second.RetryAfter);

        harness.TimeProvider.Advance(TimeSpan.FromSeconds(15));

        RateLimitAcquireResult rejected = await store.TryAcquireFixedWindowAsync(key, permitLimit: 2, window, cancellationToken: ct);
        Assert.False(rejected.Acquired);
        Assert.Equal(2, rejected.CurrentCount);
        Assert.Equal(2, rejected.PermitLimit);
        Assert.Equal(TimeSpan.FromSeconds(45), rejected.RetryAfter);

        harness.TimeProvider.Advance(TimeSpan.FromSeconds(45));

        RateLimitAcquireResult nextWindow = await store.TryAcquireFixedWindowAsync(key, permitLimit: 2, window, cancellationToken: ct);
        Assert.True(nextWindow.Acquired);
        Assert.Equal(1, nextWindow.CurrentCount);
        Assert.Equal(2, nextWindow.PermitLimit);
        Assert.Equal(TimeSpan.Zero, nextWindow.RetryAfter);
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task PermitCountGreaterThanLimit_IsRejectedWithoutConsumingQuota(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IRateLimitStore store = harness.Store;

        TimeSpan window = TimeSpan.FromMinutes(1);
        const string key = "burst:ip:198.51.100.20";

        RateLimitAcquireResult oversized = await store.TryAcquireFixedWindowAsync(
            key,
            permitLimit: 3,
            window,
            permitCount: 4,
            cancellationToken: ct);
        Assert.False(oversized.Acquired);
        Assert.Equal(0, oversized.CurrentCount);
        Assert.Equal(3, oversized.PermitLimit);
        Assert.True(oversized.RetryAfter > TimeSpan.Zero);

        RateLimitAcquireResult allowed = await store.TryAcquireFixedWindowAsync(
            key,
            permitLimit: 3,
            window,
            permitCount: 3,
            cancellationToken: ct);
        Assert.True(allowed.Acquired);
        Assert.Equal(3, allowed.CurrentCount);
        Assert.Equal(3, allowed.PermitLimit);

        IReadOnlyList<RateLimitBucketSummary> active = await store.ListActiveAsync(cancellationToken: ct);
        Assert.Single(active);
        Assert.Equal(key, active[0].PartitionKey);
        Assert.Equal(3, active[0].HitCount);
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task ResetAndPrune_WorkAsExpected(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IRateLimitStore store = harness.Store;

        TimeSpan shortWindow = TimeSpan.FromSeconds(10);
        TimeSpan longWindow = TimeSpan.FromMinutes(2);

        const string expiredKey = "short:user:1";
        const string activeKey = "long:user:2";

        Assert.True((await store.TryAcquireFixedWindowAsync(expiredKey, 5, shortWindow, cancellationToken: ct)).Acquired);
        Assert.True((await store.TryAcquireFixedWindowAsync(activeKey, 2, longWindow, cancellationToken: ct)).Acquired);
        Assert.True((await store.TryAcquireFixedWindowAsync(activeKey, 2, longWindow, cancellationToken: ct)).Acquired);
        Assert.False((await store.TryAcquireFixedWindowAsync(activeKey, 2, longWindow, cancellationToken: ct)).Acquired);

        harness.TimeProvider.Advance(TimeSpan.FromSeconds(15));

        int pruned = await store.PruneExpiredAsync(ct);
        Assert.Equal(1, pruned);
        Assert.Equal(0, await store.PruneExpiredAsync(ct));

        IReadOnlyList<RateLimitBucketSummary> remaining = await store.ListActiveAsync(cancellationToken: ct);
        Assert.Single(remaining);
        Assert.Equal(activeKey, remaining[0].PartitionKey);

        Assert.True(await store.ResetPartitionAsync(activeKey, ct));
        Assert.False(await store.ResetPartitionAsync(activeKey, ct));

        RateLimitAcquireResult afterReset = await store.TryAcquireFixedWindowAsync(activeKey, 2, longWindow, cancellationToken: ct);
        Assert.True(afterReset.Acquired);
        Assert.Equal(1, afterReset.CurrentCount);
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task ListActive_ReturnsActiveBucketsOrderedAndRespectsLimit(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IRateLimitStore store = harness.Store;

        TimeSpan window = TimeSpan.FromMinutes(5);
        Assert.True((await store.TryAcquireFixedWindowAsync("bucket:low", 10, window, permitCount: 1, cancellationToken: ct)).Acquired);
        Assert.True((await store.TryAcquireFixedWindowAsync("bucket:high", 10, window, permitCount: 5, cancellationToken: ct)).Acquired);
        Assert.True((await store.TryAcquireFixedWindowAsync("bucket:mid", 10, window, permitCount: 3, cancellationToken: ct)).Acquired);
        Assert.True((await store.TryAcquireFixedWindowAsync("bucket:expired", 10, TimeSpan.FromSeconds(5), permitCount: 9, cancellationToken: ct)).Acquired);

        harness.TimeProvider.Advance(TimeSpan.FromSeconds(10));

        IReadOnlyList<RateLimitBucketSummary> all = await store.ListActiveAsync(limit: 10, cancellationToken: ct);
        Assert.Equal(3, all.Count);
        Assert.Equal("bucket:high", all[0].PartitionKey);
        Assert.Equal(5, all[0].HitCount);
        Assert.Equal("bucket:mid", all[1].PartitionKey);
        Assert.Equal(3, all[1].HitCount);
        Assert.Equal("bucket:low", all[2].PartitionKey);
        Assert.Equal(1, all[2].HitCount);

        IReadOnlyList<RateLimitBucketSummary> limited = await store.ListActiveAsync(limit: 2, cancellationToken: ct);
        Assert.Equal(2, limited.Count);
        Assert.Equal("bucket:high", limited[0].PartitionKey);
        Assert.Equal("bucket:mid", limited[1].PartitionKey);
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task BadInput_RejectsInvalidArguments(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IRateLimitStore store = harness.Store;

        TimeSpan validWindow = TimeSpan.FromSeconds(30);
        string tooLongKey = new('k', _maxPartitionKeyLength + 1);

        ArgumentException blankEx = await Assert.ThrowsAsync<ArgumentException>(
            () => store.TryAcquireFixedWindowAsync("   ", 5, validWindow, cancellationToken: ct));
        Assert.Equal("partitionKey", blankEx.ParamName);

        ArgumentException longEx = await Assert.ThrowsAsync<ArgumentException>(
            () => store.TryAcquireFixedWindowAsync(tooLongKey, 5, validWindow, cancellationToken: ct));
        Assert.DoesNotContain(tooLongKey, longEx.Message, StringComparison.Ordinal);

        await Assert.ThrowsAsync<ArgumentException>(
            () => store.ResetPartitionAsync("", ct));
        ArgumentException resetLongEx = await Assert.ThrowsAsync<ArgumentException>(
            () => store.ResetPartitionAsync(tooLongKey, ct));
        Assert.DoesNotContain(tooLongKey, resetLongEx.Message, StringComparison.Ordinal);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.TryAcquireFixedWindowAsync("valid:key", 0, validWindow, cancellationToken: ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.TryAcquireFixedWindowAsync("valid:key", -1, validWindow, cancellationToken: ct));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.TryAcquireFixedWindowAsync("valid:key", 5, TimeSpan.Zero, cancellationToken: ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.TryAcquireFixedWindowAsync("valid:key", 5, TimeSpan.FromSeconds(-1), cancellationToken: ct));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.TryAcquireFixedWindowAsync("valid:key", 5, validWindow, permitCount: 0, cancellationToken: ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.TryAcquireFixedWindowAsync("valid:key", 5, validWindow, permitCount: -2, cancellationToken: ct));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.ListActiveAsync(limit: 0, cancellationToken: ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.ListActiveAsync(limit: 1001, cancellationToken: ct));
    }

    [Fact]
    public async Task PostgresRateLimitStore_ConcurrentBurst_EnforcesExactLimit()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);

        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: ct);
        await using PostgresRateLimitStore storeA = new(database.ConnectionString, timeProvider, useClientClock: true);
        await using PostgresRateLimitStore storeB = new(database.ConnectionString, timeProvider, useClientClock: true);
        await storeA.EnsureSchemaAsync(ct);

        const int totalRequests = 20;
        const int permitLimit = 5;
        const string key = "burst:shared:concurrent";
        TimeSpan window = TimeSpan.FromMinutes(1);

        Task<RateLimitAcquireResult>[] attempts = new Task<RateLimitAcquireResult>[totalRequests];
        for (int i = 0; i < totalRequests; i++)
        {
            PostgresRateLimitStore target = i % 2 == 0 ? storeA : storeB;
            attempts[i] = target.TryAcquireFixedWindowAsync(key, permitLimit, window, cancellationToken: ct);
        }

        RateLimitAcquireResult[] results = await Task.WhenAll(attempts);
        int acquired = results.Count(static r => r.Acquired);
        int rejected = results.Count(static r => !r.Acquired);

        Assert.Equal(permitLimit, acquired);
        Assert.Equal(totalRequests - permitLimit, rejected);

        IReadOnlyList<RateLimitBucketSummary> active = await storeA.ListActiveAsync(cancellationToken: ct);
        Assert.Single(active);
        Assert.Equal(permitLimit, active[0].HitCount);
    }

    [Fact]
    public async Task RedisRateLimitStore_ConcurrentBurst_EnforcesExactLimit()
    {
        string redisUrl = GetRedisConnectionStringOrSkip();
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeTimeProvider timeProvider = new(_fixedNow);
        string prefix = $"t{Guid.NewGuid():N}";

        await using RedisRateLimitStore storeA = new(redisUrl, timeProvider, prefix, useClientClock: true);
        await using RedisRateLimitStore storeB = new(redisUrl, timeProvider, prefix, useClientClock: true);

        const int totalRequests = 20;
        const int permitLimit = 5;
        const string key = "burst:shared:concurrent";
        TimeSpan window = TimeSpan.FromMinutes(1);

        Task<RateLimitAcquireResult>[] attempts = new Task<RateLimitAcquireResult>[totalRequests];
        for (int i = 0; i < totalRequests; i++)
        {
            RedisRateLimitStore target = i % 2 == 0 ? storeA : storeB;
            attempts[i] = target.TryAcquireFixedWindowAsync(key, permitLimit, window, cancellationToken: ct);
        }

        RateLimitAcquireResult[] results = await Task.WhenAll(attempts);
        int acquired = results.Count(static r => r.Acquired);
        int rejected = results.Count(static r => !r.Acquired);

        Assert.Equal(permitLimit, acquired);
        Assert.Equal(totalRequests - permitLimit, rejected);

        IReadOnlyList<RateLimitBucketSummary> active = await storeA.ListActiveAsync(cancellationToken: ct);
        Assert.Single(active);
        Assert.Equal(permitLimit, active[0].HitCount);
    }

    private static async Task<StoreHarness> CreateStoreAsync(string storeKind, CancellationToken ct)
    {
        FakeTimeProvider timeProvider = new(_fixedNow);

        if (string.Equals(storeKind, _memoryStore, StringComparison.Ordinal))
        {
            InMemoryRateLimitStore inMemory = new(timeProvider);
            await inMemory.EnsureSchemaAsync(ct);
            return new StoreHarness(inMemory, timeProvider, null, null);
        }

        if (string.Equals(storeKind, _postgresStore, StringComparison.Ordinal))
        {
            KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
                GetAdminConnectionString(),
                cancellationToken: ct);
            PostgresRateLimitStore postgres = new(database.ConnectionString, timeProvider, useClientClock: true);
            await postgres.EnsureSchemaAsync(ct);
            return new StoreHarness(postgres, timeProvider, postgres, database);
        }

        if (string.Equals(storeKind, _redisStore, StringComparison.Ordinal))
        {
            string redisUrl = GetRedisConnectionStringOrSkip();
            RedisRateLimitStore redis = new(redisUrl, timeProvider, $"t{Guid.NewGuid():N}", useClientClock: true);
            await redis.EnsureSchemaAsync(ct);
            return new StoreHarness(redis, timeProvider, redis, null);
        }

        throw new ArgumentOutOfRangeException(nameof(storeKind), storeKind, "Unknown rate limit store kind.");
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
            "KERN_TEST_REDIS_URL is not set; skipping Redis rate limit store contract test.");
        return configured!;
    }

    private sealed class StoreHarness(
        IRateLimitStore store,
        FakeTimeProvider timeProvider,
        IAsyncDisposable? storeDisposable,
        IAsyncDisposable? databaseDisposable) : IAsyncDisposable
    {
        public IRateLimitStore Store { get; } = store;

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
