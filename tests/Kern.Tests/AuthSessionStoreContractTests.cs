using Kern.Auth;
using Kern.Auth.Stores;
using Kern.Data.Testing;
using Kern.Redis.Drivers;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class AuthSessionStoreContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _inMemoryStore = "in-memory";
    private const string _postgresStore = "postgres";
    private const string _redisStore = "redis";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] _blankValues = ["", "   "];
    private static readonly byte[] _defaultTicket = [1, 2, 3, 4, 5];
    private static readonly byte[] _initialTicket = [1, 2, 3];
    private static readonly byte[] _renewedTicket = [4, 5, 6, 7];
    private static readonly byte[] _altTicketA = [8, 8];
    private static readonly byte[] _altTicketB = [9, 9];
    private static readonly byte[] _copiedTicketExpected = [7, 8, 9, 10];

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task CreateAndGetActiveByKeyHash_ReturnsExactRecordAndNullForUnknown(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAuthSessionStore store = harness.Store;

        Assert.Null(await store.GetActiveByKeyHashAsync("hash-missing", ct));

        Guid sessionId = Guid.CreateVersion7();
        byte[] ticket = [10, 20, 30, 40];
        DateTimeOffset expiresAt = _fixedNow.AddHours(2);

        await store.CreateAsync(sessionId, "hash-active-1", "user-1", ticket, expiresAt, ct);

        AuthSessionRecord? loaded = await store.GetActiveByKeyHashAsync("hash-active-1", ct);
        Assert.NotNull(loaded);
        Assert.Equal(sessionId, loaded.SessionId);
        Assert.Equal("user-1", loaded.UserId);
        Assert.Equal(ticket, loaded.TicketBytes);
        Assert.Equal(_fixedNow, loaded.CreatedAt);
        Assert.Equal(_fixedNow, loaded.LastSeenAt);
        Assert.Equal(expiresAt, loaded.ExpiresAt);
        Assert.Null(loaded.RevokedAt);
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task CreateAndGet_DefensivelyCopiesTicketBytes(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAuthSessionStore store = harness.Store;

        Guid sessionId = Guid.CreateVersion7();
        byte[] inputTicket = [7, 8, 9, 10];
        await store.CreateAsync(sessionId, "hash-copy", "user-1", inputTicket, _fixedNow.AddHours(1), ct);
        inputTicket[0] = 99;

        AuthSessionRecord? first = await store.GetActiveByKeyHashAsync("hash-copy", ct);
        Assert.NotNull(first);
        Assert.Equal((byte)7, first.TicketBytes[0]);

        first.TicketBytes[1] = 88;
        AuthSessionRecord? second = await store.GetActiveByKeyHashAsync("hash-copy", ct);
        Assert.NotNull(second);
        Assert.Equal(_copiedTicketExpected, second.TicketBytes);
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task GetActiveByKeyHash_ReturnsNullWhenExpired(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAuthSessionStore store = harness.Store;

        DateTimeOffset expiresAt = _fixedNow.AddMinutes(30);
        await store.CreateAsync(Guid.CreateVersion7(), "hash-exp", "user-1", _defaultTicket, expiresAt, ct);

        Assert.NotNull(await store.GetActiveByKeyHashAsync("hash-exp", ct));

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(30));
        Assert.Null(await store.GetActiveByKeyHashAsync("hash-exp", ct));

        harness.TimeProvider.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(await store.GetActiveByKeyHashAsync("hash-exp", ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task RenewByKeyHash_ExtendsExpiryAndUpdatesLastSeenAndTicket(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAuthSessionStore store = harness.Store;

        Guid sessionId = Guid.CreateVersion7();
        DateTimeOffset initialExpires = _fixedNow.AddMinutes(30);
        await store.CreateAsync(sessionId, "hash-renew", "user-1", _initialTicket, initialExpires, ct);

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(10));
        DateTimeOffset newExpires = _fixedNow.AddHours(3);

        bool renewed = await store.RenewByKeyHashAsync("hash-renew", _renewedTicket, newExpires, ct);
        Assert.True(renewed);

        AuthSessionRecord? updated = await store.GetActiveByKeyHashAsync("hash-renew", ct);
        Assert.NotNull(updated);
        Assert.Equal(sessionId, updated.SessionId);
        Assert.Equal(_renewedTicket, updated.TicketBytes);
        Assert.Equal(_fixedNow, updated.CreatedAt);
        Assert.Equal(_fixedNow.AddMinutes(10), updated.LastSeenAt);
        Assert.Equal(newExpires, updated.ExpiresAt);
        Assert.Null(updated.RevokedAt);
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task RenewByKeyHash_ReturnsFalseForUnknownExpiredOrRevoked(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAuthSessionStore store = harness.Store;

        DateTimeOffset extended = _fixedNow.AddHours(5);
        Assert.False(await store.RenewByKeyHashAsync("hash-unknown", _defaultTicket, extended, ct));

        await store.CreateAsync(Guid.CreateVersion7(), "hash-revoked", "user-1", _defaultTicket, _fixedNow.AddHours(1), ct);
        Assert.NotNull(await store.RevokeByKeyHashAsync("hash-revoked", ct));
        Assert.False(await store.RenewByKeyHashAsync("hash-revoked", _altTicketB, extended, ct));

        await store.CreateAsync(Guid.CreateVersion7(), "hash-expired", "user-1", _defaultTicket, _fixedNow.AddMinutes(5), ct);
        harness.TimeProvider.Advance(TimeSpan.FromMinutes(6));
        Assert.False(await store.RenewByKeyHashAsync("hash-expired", _altTicketA, extended, ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task RevokeByKeyHash_RevokesOnceAndHidesFromGetAndList(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAuthSessionStore store = harness.Store;

        Assert.Null(await store.RevokeByKeyHashAsync("hash-missing", ct));

        Guid sessionId = Guid.CreateVersion7();
        await store.CreateAsync(sessionId, "hash-rev", "user-1", _defaultTicket, _fixedNow.AddHours(1), ct);

        Guid? firstRevoke = await store.RevokeByKeyHashAsync("hash-rev", ct);
        Assert.Equal<Guid?>(sessionId, firstRevoke);

        Guid? secondRevoke = await store.RevokeByKeyHashAsync("hash-rev", ct);
        Assert.Null(secondRevoke);

        Assert.Null(await store.GetActiveByKeyHashAsync("hash-rev", ct));
        Assert.Empty(await store.ListActiveAsync(userId: "user-1", limit: 10, ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task RevokeById_RevokesOnceAndReturnsFalseForUnknownOrRepeated(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAuthSessionStore store = harness.Store;

        Assert.False(await store.RevokeByIdAsync(Guid.CreateVersion7(), ct));

        Guid sessionId = Guid.CreateVersion7();
        await store.CreateAsync(sessionId, "hash-rev-id", "user-1", _defaultTicket, _fixedNow.AddHours(1), ct);

        Assert.True(await store.RevokeByIdAsync(sessionId, ct));
        Assert.False(await store.RevokeByIdAsync(sessionId, ct));

        Assert.Null(await store.GetActiveByKeyHashAsync("hash-rev-id", ct));
        Assert.Empty(await store.ListActiveAsync(userId: "user-1", limit: 10, ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task RevokeAllForUser_RevokesOnlyTargetUserActiveSessionsAndReturnsEmptyOnRepeat(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAuthSessionStore store = harness.Store;

        Guid aliceSession1 = Guid.CreateVersion7();
        Guid aliceSession2 = Guid.CreateVersion7();
        Guid bobSession = Guid.CreateVersion7();
        DateTimeOffset expires = _fixedNow.AddHours(2);

        await store.CreateAsync(aliceSession1, "hash-alice-1", "alice", _defaultTicket, expires, ct);
        await store.CreateAsync(aliceSession2, "hash-alice-2", "alice", _defaultTicket, expires, ct);
        await store.CreateAsync(bobSession, "hash-bob-1", "bob", _defaultTicket, expires, ct);

        IReadOnlyList<Guid> revoked = await store.RevokeAllForUserAsync("alice", ct);
        Assert.Equal(2, revoked.Count);
        Assert.Contains(aliceSession1, revoked);
        Assert.Contains(aliceSession2, revoked);
        Assert.DoesNotContain(bobSession, revoked);

        IReadOnlyList<Guid> repeated = await store.RevokeAllForUserAsync("alice", ct);
        Assert.Empty(repeated);

        Assert.Empty(await store.ListActiveAsync(userId: "alice", limit: 10, ct));
        AuthSessionSummary bobActive = Assert.Single(await store.ListActiveAsync(userId: "bob", limit: 10, ct));
        Assert.Equal(bobSession, bobActive.SessionId);
        Assert.NotNull(await store.GetActiveByKeyHashAsync("hash-bob-1", ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task ListActive_ExcludesExpiredAndRevokedFiltersByUserRespectsLimitAndOrders(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAuthSessionStore store = harness.Store;

        // Deterministic GUIDs verify SessionId ASC tie-breaking when LastSeenAt matches.
        Guid idLow = Guid.Parse("00000000-0000-7000-8000-000000000001");
        Guid idHigh = Guid.Parse("00000000-0000-7000-8000-000000000002");
        Guid idNewest = Guid.Parse("00000000-0000-7000-8000-000000000003");
        Guid idRevoked = Guid.Parse("00000000-0000-7000-8000-000000000004");
        Guid idExpired = Guid.Parse("00000000-0000-7000-8000-000000000005");

        await store.CreateAsync(idHigh, "hash-high", "alice", _defaultTicket, _fixedNow.AddHours(2), ct);
        await store.CreateAsync(idLow, "hash-low", "alice", _defaultTicket, _fixedNow.AddHours(2), ct);
        await store.CreateAsync(idRevoked, "hash-list-rev", "alice", _defaultTicket, _fixedNow.AddHours(2), ct);
        await store.CreateAsync(idExpired, "hash-list-exp", "bob", _defaultTicket, _fixedNow.AddMinutes(5), ct);

        Assert.True(await store.RevokeByIdAsync(idRevoked, ct));

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(10));
        await store.CreateAsync(idNewest, "hash-newest", "bob", _defaultTicket, _fixedNow.AddHours(2), ct);

        IReadOnlyList<AuthSessionSummary> all = await store.ListActiveAsync(userId: null, limit: 10, ct);
        AssertSessionIds(all, idNewest, idLow, idHigh);

        IReadOnlyList<AuthSessionSummary> limited = await store.ListActiveAsync(userId: null, limit: 2, ct);
        AssertSessionIds(limited, idNewest, idLow);

        IReadOnlyList<AuthSessionSummary> aliceOnly = await store.ListActiveAsync(userId: "alice", limit: 10, ct);
        AssertSessionIds(aliceOnly, idLow, idHigh);
        Assert.All(aliceOnly, static summary => Assert.Equal("alice", summary.UserId));

        IReadOnlyList<AuthSessionSummary> bobOnly = await store.ListActiveAsync(userId: "bob", limit: 10, ct);
        AuthSessionSummary singleBob = Assert.Single(bobOnly);
        Assert.Equal(idNewest, singleBob.SessionId);

        Assert.Empty(await store.ListActiveAsync(userId: "nobody", limit: 10, ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task PruneExpired_RemovesExpiredAndRevokedWhileKeepingActive(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAuthSessionStore store = harness.Store;

        Guid activeId = Guid.CreateVersion7();
        Guid revokedId = Guid.CreateVersion7();
        Guid expiredId = Guid.CreateVersion7();

        await store.CreateAsync(activeId, "hash-prune-active", "user-1", _defaultTicket, _fixedNow.AddHours(2), ct);
        await store.CreateAsync(revokedId, "hash-prune-revoked", "user-1", _defaultTicket, _fixedNow.AddHours(2), ct);
        await store.CreateAsync(expiredId, "hash-prune-expired", "user-2", _defaultTicket, _fixedNow.AddMinutes(5), ct);

        Assert.True(await store.RevokeByIdAsync(revokedId, ct));
        harness.TimeProvider.Advance(TimeSpan.FromMinutes(10));

        int prunedFirst = await store.PruneExpiredAsync(ct);
        Assert.Equal(2, prunedFirst);

        int prunedSecond = await store.PruneExpiredAsync(ct);
        Assert.Equal(0, prunedSecond);

        AuthSessionSummary remaining = Assert.Single(await store.ListActiveAsync(limit: 10, cancellationToken: ct));
        Assert.Equal(activeId, remaining.SessionId);
        Assert.NotNull(await store.GetActiveByKeyHashAsync("hash-prune-active", ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task EnsureSchemaAsync_ConcurrentCallsSucceed(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct, ensureSchema: false);

        Task[] calls =
        [
            harness.Store.EnsureSchemaAsync(ct),
            harness.Store.EnsureSchemaAsync(ct),
            harness.Store.EnsureSchemaAsync(ct),
            harness.Store.EnsureSchemaAsync(ct),
            harness.Store.EnsureSchemaAsync(ct),
        ];

        await Task.WhenAll(calls);

        Guid sessionId = Guid.CreateVersion7();
        await harness.Store.CreateAsync(sessionId, "hash-concurrent", "user-1", _defaultTicket, _fixedNow.AddHours(1), ct);
        Assert.NotNull(await harness.Store.GetActiveByKeyHashAsync("hash-concurrent", ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    [InlineData(_redisStore)]
    public async Task StoreMethods_RejectBadInputs(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAuthSessionStore store = harness.Store;
        DateTimeOffset expires = _fixedNow.AddHours(1);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.CreateAsync(Guid.Empty, "hash-ok", "user-1", _defaultTicket, expires, ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.CreateAsync(Guid.CreateVersion7(), "hash-ok", "user-1", [], expires, ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.RenewByKeyHashAsync("hash-ok", [], expires, ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.RevokeByIdAsync(Guid.Empty, ct));

        foreach (string blank in _blankValues)
        {
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.CreateAsync(Guid.CreateVersion7(), blank, "user-1", _defaultTicket, expires, ct));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.CreateAsync(Guid.CreateVersion7(), "hash-ok", blank, _defaultTicket, expires, ct));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.GetActiveByKeyHashAsync(blank, ct));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.RenewByKeyHashAsync(blank, _defaultTicket, expires, ct));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.RevokeByKeyHashAsync(blank, ct));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.RevokeAllForUserAsync(blank, ct));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.ListActiveAsync(userId: blank, limit: 10, ct));
        }

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.ListActiveAsync(userId: null, limit: 0, ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.ListActiveAsync(userId: null, limit: -5, ct));
    }

    private static async Task<StoreHarness> CreateStoreAsync(
        string storeKind,
        CancellationToken ct,
        bool ensureSchema = true)
    {
        FakeTimeProvider timeProvider = new(_fixedNow);

        if (string.Equals(storeKind, _inMemoryStore, StringComparison.Ordinal))
        {
            InMemoryAuthSessionStore inMemory = new(timeProvider);
            if (ensureSchema)
            {
                await inMemory.EnsureSchemaAsync(ct);
            }

            return new StoreHarness(inMemory, timeProvider, null, null);
        }

        if (string.Equals(storeKind, _postgresStore, StringComparison.Ordinal))
        {
            KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
                GetAdminConnectionString(),
                cancellationToken: ct);
            PostgresAuthSessionStore postgres = new(database.ConnectionString, timeProvider, useClientClock: true);

            if (ensureSchema)
            {
                await postgres.EnsureSchemaAsync(ct);
            }

            return new StoreHarness(postgres, timeProvider, postgres, database);
        }

        if (string.Equals(storeKind, _redisStore, StringComparison.Ordinal))
        {
            string redisUrl = GetRedisConnectionStringOrSkip();
            RedisAuthSessionStore redis = new(redisUrl, timeProvider, $"t{Guid.NewGuid():N}", useClientClock: true);

            if (ensureSchema)
            {
                await redis.EnsureSchemaAsync(ct);
            }

            return new StoreHarness(redis, timeProvider, redis, null);
        }

        throw new ArgumentOutOfRangeException(nameof(storeKind), storeKind, "Unknown auth session store kind.");
    }

    private static void AssertSessionIds(IReadOnlyList<AuthSessionSummary> summaries, params Guid[] expected) =>
        Assert.Equal(expected, summaries.Select(static s => s.SessionId));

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
            "KERN_TEST_REDIS_URL is not set; skipping Redis auth session store contract test.");
        return configured!;
    }

    private sealed class StoreHarness(
        IAuthSessionStore store,
        FakeTimeProvider timeProvider,
        IAsyncDisposable? storeDisposable,
        IAsyncDisposable? databaseDisposable) : IAsyncDisposable
    {
        public IAuthSessionStore Store { get; } = store;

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
