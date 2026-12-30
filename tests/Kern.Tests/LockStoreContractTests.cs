using Kern.Core.Locks;
using Kern.Data.Locks;
using Kern.Data.Testing;
using Kern.Redis.Drivers;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class LockStoreContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _memoryStore = "memory";
    private const string _postgresStore = "postgres";
    private const string _redisStore = "redis";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task AcquireAndContention_OnlyOneHolderAtATime(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        ILockStore store = harness.Store;
        Assert.Equal(storeKind, store.DriverName);

        const string name = "billing:invoice-run";
        Guid ownerA = Guid.NewGuid();
        Guid ownerB = Guid.NewGuid();

        LockAcquireResult first = await store.TryAcquireAsync(name, ownerA, TimeSpan.FromMinutes(1), ct);
        Assert.True(first.Acquired);
        Assert.Equal(1, first.FencingToken);
        Assert.Equal(_fixedNow.AddMinutes(1), first.ExpiresAt);

        LockAcquireResult contendedByB = await store.TryAcquireAsync(name, ownerB, TimeSpan.FromMinutes(1), ct);
        Assert.False(contendedByB.Acquired);
        Assert.Equal(0, contendedByB.FencingToken);

        // Locks are non-reentrant even for the same owner token.
        LockAcquireResult contendedByA = await store.TryAcquireAsync(name, ownerA, TimeSpan.FromMinutes(1), ct);
        Assert.False(contendedByA.Acquired);
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task ExpiryReclaimAndStaleHolderRejection_EnforceFencing(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        ILockStore store = harness.Store;

        const string name = "reports:daily-rollup";
        Guid ownerA = Guid.NewGuid();
        Guid ownerB = Guid.NewGuid();

        LockAcquireResult first = await store.TryAcquireAsync(name, ownerA, TimeSpan.FromSeconds(30), ct);
        Assert.True(first.Acquired);
        Assert.Equal(1, first.FencingToken);

        // Advance right up to expiry boundary (expires_at <= now is reclaimable).
        harness.TimeProvider.Advance(TimeSpan.FromSeconds(30));

        Assert.False((await store.RenewAsync(name, ownerA, first.FencingToken, TimeSpan.FromSeconds(30), ct)).Acquired);
        Assert.False(await store.ReleaseAsync(name, ownerA, first.FencingToken, ct));

        LockAcquireResult second = await store.TryAcquireAsync(name, ownerB, TimeSpan.FromMinutes(1), ct);
        Assert.True(second.Acquired);
        Assert.True(second.FencingToken > first.FencingToken);

        // Stale holder A cannot renew or release B's lease even when passing B's token or A's token.
        Assert.False((await store.RenewAsync(name, ownerA, first.FencingToken, TimeSpan.FromMinutes(1), ct)).Acquired);
        Assert.False((await store.RenewAsync(name, ownerA, second.FencingToken, TimeSpan.FromMinutes(1), ct)).Acquired);
        Assert.False((await store.RenewAsync(name, ownerB, first.FencingToken, TimeSpan.FromMinutes(1), ct)).Acquired);
        Assert.False(await store.ReleaseAsync(name, ownerA, first.FencingToken, ct));
        Assert.False(await store.ReleaseAsync(name, ownerA, second.FencingToken, ct));
        Assert.False(await store.ReleaseAsync(name, ownerB, first.FencingToken, ct));

        // B's lease remains active and can still be renewed and released.
        LockAcquireResult renewed = await store.RenewAsync(name, ownerB, second.FencingToken, TimeSpan.FromMinutes(2), ct);
        Assert.True(renewed.Acquired);
        Assert.Equal(second.FencingToken, renewed.FencingToken);
        Assert.Equal(harness.TimeProvider.GetUtcNow().AddMinutes(2), renewed.ExpiresAt);

        Assert.True(await store.ReleaseAsync(name, ownerB, second.FencingToken, ct));
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task FencingToken_StrictlyIncreasesAcrossReleaseExpiryAndForceRelease(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        ILockStore store = harness.Store;

        const string name = "monotonic:job";
        List<long> tokens = [];

        // 1. Acquire + clean release
        Guid owner1 = Guid.NewGuid();
        LockAcquireResult r1 = await store.TryAcquireAsync(name, owner1, TimeSpan.FromSeconds(10), ct);
        Assert.True(r1.Acquired);
        Assert.True(await store.ReleaseAsync(name, owner1, r1.FencingToken, ct));
        tokens.Add(r1.FencingToken);

        // 2. Acquire + expiry
        Guid owner2 = Guid.NewGuid();
        LockAcquireResult r2 = await store.TryAcquireAsync(name, owner2, TimeSpan.FromSeconds(10), ct);
        Assert.True(r2.Acquired);
        harness.TimeProvider.Advance(TimeSpan.FromSeconds(15));
        tokens.Add(r2.FencingToken);

        // 3. Acquire + force release
        Guid owner3 = Guid.NewGuid();
        LockAcquireResult r3 = await store.TryAcquireAsync(name, owner3, TimeSpan.FromSeconds(30), ct);
        Assert.True(r3.Acquired);
        Assert.True(await store.ForceReleaseAsync(name, ct));
        Assert.False(await store.ForceReleaseAsync(name, ct));
        Assert.False(await store.ReleaseAsync(name, owner3, r3.FencingToken, ct));
        Assert.False((await store.RenewAsync(name, owner3, r3.FencingToken, TimeSpan.FromSeconds(30), ct)).Acquired);
        tokens.Add(r3.FencingToken);

        // 4. Re-acquire after force release
        Guid owner4 = Guid.NewGuid();
        LockAcquireResult r4 = await store.TryAcquireAsync(name, owner4, TimeSpan.FromSeconds(30), ct);
        Assert.True(r4.Acquired);
        tokens.Add(r4.FencingToken);

        for (int i = 1; i < tokens.Count; i++)
        {
            Assert.True(tokens[i] > tokens[i - 1], $"Expected token[{i}]={tokens[i]} > token[{i - 1}]={tokens[i - 1]}.");
        }
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task ListActive_ReturnsHashedNamesSortedAndRespectsLimit(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        ILockStore store = harness.Store;

        const string secretA = "tenant-secret-alpha";
        const string secretB = "tenant-secret-beta";
        const string expiredName = "tenant-secret-expired";

        Assert.True((await store.TryAcquireAsync(expiredName, Guid.NewGuid(), TimeSpan.FromSeconds(5), ct)).Acquired);
        Assert.True((await store.TryAcquireAsync(secretA, Guid.NewGuid(), TimeSpan.FromMinutes(1), ct)).Acquired);
        Assert.True((await store.TryAcquireAsync(secretB, Guid.NewGuid(), TimeSpan.FromMinutes(5), ct)).Acquired);

        harness.TimeProvider.Advance(TimeSpan.FromSeconds(10));

        IReadOnlyList<LockSummary> allActive = await store.ListActiveAsync(limit: 10, ct);
        Assert.Equal(2, allActive.Count);
        Assert.Equal(KernLockValidation.ComputeNameHash(secretB), allActive[0].NameHash);
        Assert.Equal(KernLockValidation.ComputeNameHash(secretA), allActive[1].NameHash);

        foreach (LockSummary summary in allActive)
        {
            Assert.DoesNotContain(secretA, summary.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(secretB, summary.ToString(), StringComparison.Ordinal);
        }

        IReadOnlyList<LockSummary> limited = await store.ListActiveAsync(limit: 1, ct);
        Assert.Single(limited);
        Assert.Equal(KernLockValidation.ComputeNameHash(secretB), limited[0].NameHash);
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task ConcurrentAcquireRace_HasExactlyOneWinner(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        ILockStore store = harness.Store;

        const string name = "race:critical-section";
        const int contenders = 16;

        Task<LockAcquireResult>[] tasks = new Task<LockAcquireResult>[contenders];
        for (int i = 0; i < contenders; i++)
        {
            tasks[i] = store.TryAcquireAsync(name, Guid.NewGuid(), TimeSpan.FromMinutes(1), ct);
        }

        LockAcquireResult[] results = await Task.WhenAll(tasks);
        LockAcquireResult winner = Assert.Single(results, static r => r.Acquired);
        Assert.Equal(1, winner.FencingToken);
        Assert.Equal(contenders - 1, results.Count(static r => !r.Acquired));
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task ManagerWaitPolling_AcquiresOnceReleasedAndThrowsWhenTimedOut(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct, useRealClock: true);
        KernLockManager manager = new(harness.Store, TimeProvider.System);

        const string name = "wait:polling-lock";
        IKernLockLease holder = await manager.AcquireAsync(name, TimeSpan.FromSeconds(10), cancellationToken: ct);

        try
        {
            // Immediate contention throws KernLockContentionException (also a TimeoutException).
            KernLockContentionException ex = await Assert.ThrowsAsync<KernLockContentionException>(
                () => manager.AcquireAsync(name, TimeSpan.FromSeconds(10), wait: TimeSpan.FromMilliseconds(40), ct));
            Assert.IsAssignableFrom<TimeoutException>(ex);
            Assert.DoesNotContain(name, ex.Message, StringComparison.Ordinal);
            Assert.Contains(KernLockValidation.ComputeTelemetryHash(name), ex.Message, StringComparison.Ordinal);

            // Release shortly after waiter starts polling; waiter should acquire with higher fencing token.
            Task releaseTask = Task.Run(
                async () =>
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(60), ct);
                    Assert.True(await holder.ReleaseAsync(ct));
                    Assert.False(await holder.ReleaseAsync(ct)); // idempotent
                },
                ct);

            await using IKernLockLease waiter = await manager.AcquireAsync(
                name,
                TimeSpan.FromSeconds(10),
                wait: TimeSpan.FromSeconds(2),
                cancellationToken: ct);

            await releaseTask;
            Assert.True(waiter.FencingToken > holder.FencingToken);
            Assert.True(await waiter.RenewAsync(TimeSpan.FromSeconds(20), ct));
        }
        finally
        {
            await holder.DisposeAsync();
        }
    }

    [Fact]
    public async Task ProductionAuthoritativeClock_PostgresAndRedis_RoundTrip()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string name = "prod-clock:check";

        await using (KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: ct))
        await using (PostgresLockStore postgres = new(database.ConnectionString, TimeProvider.System, useClientClock: false))
        {
            await AssertProductionRoundTripAsync(postgres, name, ct);
        }

        string redisUrl = GetRedisConnectionStringOrSkip();
        await using (RedisLockStore redis = new(redisUrl, TimeProvider.System, $"t{Guid.NewGuid():N}", useClientClock: false))
        {
            await AssertProductionRoundTripAsync(redis, name, ct);
        }
    }

    private static async Task AssertProductionRoundTripAsync(ILockStore store, string name, CancellationToken ct)
    {
        await store.EnsureSchemaAsync(ct);
        KernLockManager manager = new(store, TimeProvider.System);

        await using IKernLockLease lease = await manager.AcquireAsync(name, TimeSpan.FromSeconds(30), cancellationToken: ct);
        Assert.Equal(1, lease.FencingToken);
        Assert.Null(await manager.TryAcquireAsync(name, TimeSpan.FromSeconds(30), cancellationToken: ct));
        Assert.True(await lease.RenewAsync(TimeSpan.FromSeconds(45), ct));
        Assert.Single(await store.ListActiveAsync(10, ct));
        Assert.True(await lease.ReleaseAsync(ct));
        Assert.False(await lease.ReleaseAsync(ct));
        Assert.Empty(await store.ListActiveAsync(10, ct));
    }

    private static async Task<StoreHarness> CreateStoreAsync(
        string storeKind,
        CancellationToken ct,
        bool useRealClock = false)
    {
        FakeTimeProvider timeProvider = new(_fixedNow);
        TimeProvider effectiveClock = useRealClock ? TimeProvider.System : timeProvider;

        if (string.Equals(storeKind, _memoryStore, StringComparison.Ordinal))
        {
            InMemoryLockStore inMemory = new(effectiveClock);
            await inMemory.EnsureSchemaAsync(ct);
            return new StoreHarness(inMemory, timeProvider, null, null);
        }

        if (string.Equals(storeKind, _postgresStore, StringComparison.Ordinal))
        {
            KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
                GetAdminConnectionString(),
                cancellationToken: ct);
            PostgresLockStore postgres = new(database.ConnectionString, effectiveClock, useClientClock: !useRealClock);
            await postgres.EnsureSchemaAsync(ct);
            return new StoreHarness(postgres, timeProvider, postgres, database);
        }

        if (string.Equals(storeKind, _redisStore, StringComparison.Ordinal))
        {
            string redisUrl = GetRedisConnectionStringOrSkip();
            RedisLockStore redis = new(redisUrl, effectiveClock, $"t{Guid.NewGuid():N}", useClientClock: !useRealClock);
            await redis.EnsureSchemaAsync(ct);
            return new StoreHarness(redis, timeProvider, redis, null);
        }

        throw new ArgumentOutOfRangeException(nameof(storeKind), storeKind, "Unknown lock store kind.");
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
            "KERN_TEST_REDIS_URL is not set; skipping Redis lock store contract test.");
        return configured!;
    }

    private sealed class StoreHarness(
        ILockStore store,
        FakeTimeProvider timeProvider,
        IAsyncDisposable? storeDisposable,
        IAsyncDisposable? databaseDisposable) : IAsyncDisposable
    {
        public ILockStore Store { get; } = store;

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
