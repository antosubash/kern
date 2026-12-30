using System.Text;
using Kern.Core.Idempotency;
using Kern.Data.Idempotency;
using Kern.Data.Testing;
using Kern.Redis.Drivers;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Kern.Tests;

public sealed class IdempotencyStoreContractTests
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
    public async Task ClaimCompleteAndReplay_RoundTripsStatusContentTypeHeadersAndBody(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IIdempotencyStore store = harness.Store;
        Assert.Equal(storeKind, store.DriverName);

        string scopeHash = KernIdempotencyValidation.ComputeScopeHash("key-1", "user:alice", "POST", "/api/tasks");
        string requestHash = KernIdempotencyValidation.ComputeRequestHash("POST", "/api/tasks", "", "application/json", [1, 2, 3]);
        Guid owner = Guid.NewGuid();

        IdempotencyClaimResult first = await store.TryClaimAsync(scopeHash, requestHash, owner, TimeSpan.FromMinutes(2), ct);
        Assert.Equal(IdempotencyClaimState.Claimed, first.State);
        Assert.Equal(owner, first.OwnerToken);

        IdempotencyClaimResult inFlight = await store.TryClaimAsync(scopeHash, requestHash, Guid.NewGuid(), TimeSpan.FromMinutes(2), ct);
        Assert.Equal(IdempotencyClaimState.InProgress, inFlight.State);

        byte[] body = Encoding.UTF8.GetBytes("""{"id":42,"title":"Ship idempotency"}""");
        Dictionary<string, string[]> headers = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Location"] = ["/api/tasks/42"],
            ["X-Request-Id"] = ["req-123"],
            ["Set-Cookie"] = ["session=should-never-store"],
            ["Authorization"] = ["Bearer secret-should-never-store"],
        };
        IdempotencyRecord record = new(201, "application/json; charset=utf-8", headers, body);

        bool completed = await store.CompleteAsync(scopeHash, owner, requestHash, record, TimeSpan.FromHours(1), ct);
        Assert.True(completed);

        // Mutate original buffers after completion to confirm store cloned defensively.
        body[0] = (byte)'X';
        headers["Location"][0] = "/mutated";

        IdempotencyClaimResult replay = await store.TryClaimAsync(scopeHash, requestHash, Guid.NewGuid(), TimeSpan.FromMinutes(2), ct);
        Assert.Equal(IdempotencyClaimState.Completed, replay.State);
        Assert.NotNull(replay.Response);
        Assert.Equal(201, replay.Response.StatusCode);
        Assert.Equal("application/json; charset=utf-8", replay.Response.ContentType);
        Assert.Equal("""{"id":42,"title":"Ship idempotency"}""", Encoding.UTF8.GetString(replay.Response.Body));
        Assert.Equal(["/api/tasks/42"], replay.Response.Headers["Location"]);
        Assert.Equal(["req-123"], replay.Response.Headers["X-Request-Id"]);
        Assert.False(replay.Response.Headers.ContainsKey("Set-Cookie"));
        Assert.False(replay.Response.Headers.ContainsKey("Authorization"));
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task DifferentRequestHash_ReturnsHashMismatchWhileInFlightAndCompleted(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IIdempotencyStore store = harness.Store;

        string scopeHash = KernIdempotencyValidation.ComputeScopeHash("key-2", "anon", "POST", "/api/tasks");
        string requestHashA = KernIdempotencyValidation.ComputeRequestHash("POST", "/api/tasks", "", "application/json", [1]);
        string requestHashB = KernIdempotencyValidation.ComputeRequestHash("POST", "/api/tasks", "", "application/json", [2]);
        Guid owner = Guid.NewGuid();

        Assert.Equal(
            IdempotencyClaimState.Claimed,
            (await store.TryClaimAsync(scopeHash, requestHashA, owner, TimeSpan.FromMinutes(2), ct)).State);

        Assert.Equal(
            IdempotencyClaimState.HashMismatch,
            (await store.TryClaimAsync(scopeHash, requestHashB, Guid.NewGuid(), TimeSpan.FromMinutes(2), ct)).State);

        IdempotencyRecord record = new(200, "text/plain", new Dictionary<string, string[]>(), "ok"u8.ToArray());
        Assert.True(await store.CompleteAsync(scopeHash, owner, requestHashA, record, TimeSpan.FromHours(1), ct));

        Assert.Equal(
            IdempotencyClaimState.HashMismatch,
            (await store.TryClaimAsync(scopeHash, requestHashB, Guid.NewGuid(), TimeSpan.FromMinutes(2), ct)).State);
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task StaleOwnerFencingAndExpiryReclaim_PreventOverwrite(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IIdempotencyStore store = harness.Store;

        string scopeHash = KernIdempotencyValidation.ComputeScopeHash("key-3", "anon", "POST", "/api/tasks");
        string requestHash = KernIdempotencyValidation.ComputeRequestHash("POST", "/api/tasks", "", "application/json", [9]);
        Guid ownerA = Guid.NewGuid();
        Guid ownerB = Guid.NewGuid();

        Assert.Equal(
            IdempotencyClaimState.Claimed,
            (await store.TryClaimAsync(scopeHash, requestHash, ownerA, TimeSpan.FromSeconds(30), ct)).State);

        // Wrong owner cannot complete or release.
        IdempotencyRecord staleRecord = new(201, "text/plain", new Dictionary<string, string[]>(), "stale"u8.ToArray());
        Assert.False(await store.CompleteAsync(scopeHash, ownerB, requestHash, staleRecord, TimeSpan.FromMinutes(5), ct));
        Assert.False(await store.ReleaseAsync(scopeHash, ownerB, ct));

        // Advance to expiry boundary so owner B can reclaim.
        harness.TimeProvider.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal(
            IdempotencyClaimState.Claimed,
            (await store.TryClaimAsync(scopeHash, requestHash, ownerB, TimeSpan.FromMinutes(1), ct)).State);

        // Stale owner A cannot complete or release B's active claim.
        Assert.False(await store.CompleteAsync(scopeHash, ownerA, requestHash, staleRecord, TimeSpan.FromMinutes(5), ct));
        Assert.False(await store.ReleaseAsync(scopeHash, ownerA, ct));

        IdempotencyRecord freshRecord = new(201, "text/plain", new Dictionary<string, string[]>(), "fresh"u8.ToArray());
        Assert.True(await store.CompleteAsync(scopeHash, ownerB, requestHash, freshRecord, TimeSpan.FromMinutes(5), ct));

        // Release cannot delete a completed entry even with the winning owner token.
        Assert.False(await store.ReleaseAsync(scopeHash, ownerB, ct));

        IdempotencyClaimResult replay = await store.TryClaimAsync(scopeHash, requestHash, Guid.NewGuid(), TimeSpan.FromMinutes(1), ct);
        Assert.Equal(IdempotencyClaimState.Completed, replay.State);
        Assert.Equal("fresh", Encoding.UTF8.GetString(replay.Response!.Body));
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task ReleaseAndPruneExpired_CleanUpEntries(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IIdempotencyStore store = harness.Store;

        string releasedScope = KernIdempotencyValidation.ComputeScopeHash("key-release", "anon", "POST", "/api/tasks");
        string expiredScope = KernIdempotencyValidation.ComputeScopeHash("key-expired", "anon", "POST", "/api/tasks");
        string activeScope = KernIdempotencyValidation.ComputeScopeHash("key-active", "anon", "POST", "/api/tasks");
        string requestHash = KernIdempotencyValidation.ComputeRequestHash("POST", "/api/tasks", "", "application/json", [5]);

        Guid releasedOwner = Guid.NewGuid();
        Assert.Equal(
            IdempotencyClaimState.Claimed,
            (await store.TryClaimAsync(releasedScope, requestHash, releasedOwner, TimeSpan.FromMinutes(1), ct)).State);
        Assert.True(await store.ReleaseAsync(releasedScope, releasedOwner, ct));
        Assert.False(await store.ReleaseAsync(releasedScope, releasedOwner, ct));

        // Released key can be claimed immediately again.
        Assert.Equal(
            IdempotencyClaimState.Claimed,
            (await store.TryClaimAsync(releasedScope, requestHash, Guid.NewGuid(), TimeSpan.FromMinutes(1), ct)).State);

        Guid expiredOwner = Guid.NewGuid();
        Assert.Equal(
            IdempotencyClaimState.Claimed,
            (await store.TryClaimAsync(expiredScope, requestHash, expiredOwner, TimeSpan.FromMinutes(1), ct)).State);
        Assert.True(await store.CompleteAsync(
            expiredScope,
            expiredOwner,
            requestHash,
            new IdempotencyRecord(200, "text/plain", new Dictionary<string, string[]>(), "old"u8.ToArray()),
            TimeSpan.FromSeconds(30),
            ct));

        Guid activeOwner = Guid.NewGuid();
        Assert.Equal(
            IdempotencyClaimState.Claimed,
            (await store.TryClaimAsync(activeScope, requestHash, activeOwner, TimeSpan.FromMinutes(5), ct)).State);
        Assert.True(await store.CompleteAsync(
            activeScope,
            activeOwner,
            requestHash,
            new IdempotencyRecord(200, "text/plain", new Dictionary<string, string[]>(), "active"u8.ToArray()),
            TimeSpan.FromMinutes(10),
            ct));

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(2));

        int pruned = await store.PruneExpiredAsync(ct);
        Assert.Equal(2, pruned);

        // Active record survives prune.
        IdempotencyClaimResult activeReplay = await store.TryClaimAsync(activeScope, requestHash, Guid.NewGuid(), TimeSpan.FromMinutes(1), ct);
        Assert.Equal(IdempotencyClaimState.Completed, activeReplay.State);
        Assert.Equal("active", Encoding.UTF8.GetString(activeReplay.Response!.Body));
    }

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task ConcurrentClaimRace_HasExactlyOneWinner(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IIdempotencyStore store = harness.Store;

        string scopeHash = KernIdempotencyValidation.ComputeScopeHash("key-race", "user:1", "POST", "/api/tasks");
        string requestHash = KernIdempotencyValidation.ComputeRequestHash("POST", "/api/tasks", "", "application/json", [7, 8]);
        const int contenders = 16;

        Task<IdempotencyClaimResult>[] tasks = new Task<IdempotencyClaimResult>[contenders];
        for (int i = 0; i < contenders; i++)
        {
            tasks[i] = store.TryClaimAsync(scopeHash, requestHash, Guid.NewGuid(), TimeSpan.FromMinutes(1), ct);
        }

        IdempotencyClaimResult[] results = await Task.WhenAll(tasks);
        Assert.Single(results, static r => r.State == IdempotencyClaimState.Claimed);
        Assert.Equal(contenders - 1, results.Count(static r => r.State == IdempotencyClaimState.InProgress));
    }

    [Fact]
    public async Task ProductionAuthoritativeClock_PostgresAndRedis_RoundTripAndNoRawKeysInRedis()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        const string secretRawKey = "secret-raw-idempotency-key-12345";
        const string secretUserId = "secret-user-id-98765";
        string scopeHash = KernIdempotencyValidation.ComputeScopeHash(secretRawKey, $"user:{secretUserId}", "POST", "/api/orders");
        string requestHash = KernIdempotencyValidation.ComputeRequestHash("POST", "/api/orders", "", "application/json", [1]);

        await using (KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: ct))
        await using (PostgresIdempotencyStore postgres = new(database.ConnectionString, TimeProvider.System, useClientClock: false))
        {
            await AssertProductionRoundTripAsync(postgres, scopeHash, requestHash, ct);
        }

        string redisUrl = GetRedisConnectionStringOrSkip();
        string prefix = $"t{Guid.NewGuid():N}";
        await using ConnectionMultiplexer multiplexer = await ConnectionMultiplexer.ConnectAsync(redisUrl);
        await using RedisIdempotencyStore redis = new(multiplexer, TimeProvider.System, prefix, useClientClock: false);
        await AssertProductionRoundTripAsync(redis, scopeHash, requestHash, ct);

        // Confirm raw idempotency key and user ID never appear in Redis keyspace (Rule 14).
        IServer server = multiplexer.GetServer(multiplexer.GetEndPoints()[0]);
        await foreach (RedisKey key in server.KeysAsync(pattern: $"*{prefix}*"))
        {
            string keyText = key.ToString();
            Assert.DoesNotContain(secretRawKey, keyText, StringComparison.Ordinal);
            Assert.DoesNotContain(secretUserId, keyText, StringComparison.Ordinal);
        }
    }

    private static async Task AssertProductionRoundTripAsync(
        IIdempotencyStore store,
        string scopeHash,
        string requestHash,
        CancellationToken ct)
    {
        await store.EnsureSchemaAsync(ct);
        Guid owner = Guid.NewGuid();
        IdempotencyClaimResult claim = await store.TryClaimAsync(scopeHash, requestHash, owner, TimeSpan.FromSeconds(30), ct);
        Assert.Equal(IdempotencyClaimState.Claimed, claim.State);

        IdempotencyRecord record = new(201, "application/json", new Dictionary<string, string[]>(), "{}"u8.ToArray());
        Assert.True(await store.CompleteAsync(scopeHash, owner, requestHash, record, TimeSpan.FromMinutes(1), ct));

        IdempotencyClaimResult replay = await store.TryClaimAsync(scopeHash, requestHash, Guid.NewGuid(), TimeSpan.FromSeconds(30), ct);
        Assert.Equal(IdempotencyClaimState.Completed, replay.State);
        Assert.Equal(201, replay.Response!.StatusCode);
    }

    private static async Task<StoreHarness> CreateStoreAsync(string storeKind, CancellationToken ct)
    {
        FakeTimeProvider timeProvider = new(_fixedNow);

        if (string.Equals(storeKind, _memoryStore, StringComparison.Ordinal))
        {
            InMemoryIdempotencyStore inMemory = new(timeProvider);
            await inMemory.EnsureSchemaAsync(ct);
            return new StoreHarness(inMemory, timeProvider, null, null);
        }

        if (string.Equals(storeKind, _postgresStore, StringComparison.Ordinal))
        {
            KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
                GetAdminConnectionString(),
                cancellationToken: ct);
            PostgresIdempotencyStore postgres = new(database.ConnectionString, timeProvider, useClientClock: true);
            await postgres.EnsureSchemaAsync(ct);
            return new StoreHarness(postgres, timeProvider, postgres, database);
        }

        if (string.Equals(storeKind, _redisStore, StringComparison.Ordinal))
        {
            string redisUrl = GetRedisConnectionStringOrSkip();
            RedisIdempotencyStore redis = new(redisUrl, timeProvider, $"t{Guid.NewGuid():N}", useClientClock: true);
            await redis.EnsureSchemaAsync(ct);
            return new StoreHarness(redis, timeProvider, redis, null);
        }

        throw new ArgumentOutOfRangeException(nameof(storeKind), storeKind, "Unknown idempotency store kind.");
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
            "KERN_TEST_REDIS_URL is not set; skipping Redis idempotency store contract test.");
        return configured!;
    }

    private sealed class StoreHarness(
        IIdempotencyStore store,
        FakeTimeProvider timeProvider,
        IAsyncDisposable? storeDisposable,
        IAsyncDisposable? databaseDisposable) : IAsyncDisposable
    {
        public IIdempotencyStore Store { get; } = store;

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
