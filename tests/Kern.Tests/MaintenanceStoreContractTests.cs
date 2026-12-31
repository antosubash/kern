using Kern.Core.Maintenance;
using Kern.Data.Maintenance;
using Kern.Data.Testing;
using Kern.Redis.Drivers;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class MaintenanceStoreContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _memoryStore = "memory";
    private const string _postgresStore = "postgres";
    private const string _redisStore = "redis";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task InitialState_IsDisabled_AndEnableDisableRoundTripsCleanly(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IMaintenanceStore store = harness.Store;
        Assert.Equal(storeKind, store.DriverName);

        MaintenanceState initial = await store.GetStateAsync(ct);
        Assert.False(initial.IsEnabled);
        Assert.Null(initial.BypassSecretHash);
        Assert.False(initial.PauseQueueWorkers);

        string secretHash = KernMaintenanceValidation.ComputeSecretHash("super-secret-bypass-token-2026");
        harness.TimeProvider.Advance(TimeSpan.FromMinutes(1));

        MaintenanceState enabled = await store.EnableAsync(
            retryAfterSeconds: 120,
            message: "Database migration in progress.",
            bypassSecretHash: secretHash,
            pauseQueueWorkers: true,
            cancellationToken: ct);

        Assert.True(enabled.IsEnabled);
        Assert.Equal(120, enabled.RetryAfterSeconds);
        Assert.Equal("Database migration in progress.", enabled.Message);
        Assert.Equal(secretHash, enabled.BypassSecretHash);
        Assert.True(enabled.PauseQueueWorkers);
        Assert.Equal(_fixedNow.AddMinutes(1), enabled.UpdatedAt);

        MaintenanceState fetched = await store.GetStateAsync(ct);
        Assert.Equal(enabled, fetched);

        // Re-enabling overwrites previous fields atomically (e.g. clearing secret and unpausing workers).
        harness.TimeProvider.Advance(TimeSpan.FromMinutes(1));
        MaintenanceState updated = await store.EnableAsync(
            retryAfterSeconds: 45,
            message: null,
            bypassSecretHash: null,
            pauseQueueWorkers: false,
            cancellationToken: ct);

        Assert.True(updated.IsEnabled);
        Assert.Equal(45, updated.RetryAfterSeconds);
        Assert.Null(updated.Message);
        Assert.Null(updated.BypassSecretHash);
        Assert.False(updated.PauseQueueWorkers);
        Assert.Equal(_fixedNow.AddMinutes(2), updated.UpdatedAt);

        // Disabling clears all maintenance state and secret hash.
        harness.TimeProvider.Advance(TimeSpan.FromMinutes(1));
        MaintenanceState disabled = await store.DisableAsync(ct);
        Assert.False(disabled.IsEnabled);
        Assert.Null(disabled.Message);
        Assert.Null(disabled.BypassSecretHash);
        Assert.False(disabled.PauseQueueWorkers);
        Assert.Equal(_fixedNow.AddMinutes(3), disabled.UpdatedAt);

        MaintenanceState afterDisable = await store.GetStateAsync(ct);
        Assert.False(afterDisable.IsEnabled);
        Assert.Null(afterDisable.BypassSecretHash);
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task InvalidInputs_AreRejectedByEveryDriver(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IMaintenanceStore store = harness.Store;

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.EnableAsync(0, "msg", null, false, ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.EnableAsync(86_401, "msg", null, false, ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.EnableAsync(60, new string('x', 501), null, false, ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.EnableAsync(60, "bad\0msg", null, false, ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.EnableAsync(60, "msg", "not-a-sha256-hex-digest", false, ct));
    }

    [Theory]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task ServerClock_ProducesRecentUtcTimestamps(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct, useRealClock: true);

        DateTimeOffset before = TimeProvider.System.GetUtcNow().AddSeconds(-5);
        MaintenanceState enabled = await harness.Store.EnableAsync(60, "Live clock check", null, false, ct);
        DateTimeOffset after = TimeProvider.System.GetUtcNow().AddSeconds(5);

        Assert.InRange(enabled.UpdatedAt, before, after);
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
            InMemoryMaintenanceStore inMemory = new(effectiveClock);
            await inMemory.EnsureSchemaAsync(ct);
            return new StoreHarness(inMemory, timeProvider, null, null);
        }

        if (string.Equals(storeKind, _postgresStore, StringComparison.Ordinal))
        {
            KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
                GetAdminConnectionString(),
                cancellationToken: ct);
            PostgresMaintenanceStore postgres = new(database.ConnectionString, effectiveClock, useClientClock: !useRealClock);
            await postgres.EnsureSchemaAsync(ct);
            return new StoreHarness(postgres, timeProvider, postgres, database);
        }

        if (string.Equals(storeKind, _redisStore, StringComparison.Ordinal))
        {
            string redisUrl = GetRedisConnectionStringOrSkip();
            RedisMaintenanceStore redis = new(redisUrl, effectiveClock, $"t{Guid.NewGuid():N}", useClientClock: !useRealClock);
            await redis.EnsureSchemaAsync(ct);
            return new StoreHarness(redis, timeProvider, redis, null);
        }

        throw new ArgumentOutOfRangeException(nameof(storeKind), storeKind, "Unknown maintenance store kind.");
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
            "KERN_TEST_REDIS_URL is not set; skipping Redis maintenance store contract test.");
        return configured!;
    }

    private sealed class StoreHarness(
        IMaintenanceStore store,
        FakeTimeProvider timeProvider,
        IAsyncDisposable? storeDisposable,
        IAsyncDisposable? databaseDisposable) : IAsyncDisposable
    {
        public IMaintenanceStore Store { get; } = store;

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
