using Kern.Auth;
using Kern.Auth.Stores;
using Kern.Data.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class ApiTokenStoreContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _inMemoryStore = "in-memory";
    private const string _postgresStore = "postgres";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] _blankValues = ["", "   "];
    private static readonly string[] _defaultScopes = ["tasks:read", "tasks:write"];

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task CreateAndValidateAndTouch_ReturnsSummaryUpdatesLastUsedAndNullForUnknown(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IApiTokenStore store = harness.Store;

        Assert.Null(await store.ValidateAndTouchByHashAsync("hash-missing", ct));

        Guid tokenId = Guid.CreateVersion7();
        DateTimeOffset expiresAt = _fixedNow.AddHours(2);

        ApiTokenSummary created = await store.CreateAsync(
            tokenId,
            "hash-active-1",
            "user-1",
            "CI Runner",
            _defaultScopes,
            expiresAt,
            ct);

        Assert.Equal(tokenId, created.TokenId);
        Assert.Equal("user-1", created.UserId);
        Assert.Equal("CI Runner", created.Name);
        Assert.Equal(_defaultScopes, created.Scopes);
        Assert.Equal(_fixedNow, created.CreatedAt);
        Assert.Null(created.LastUsedAt);
        Assert.Equal(expiresAt, created.ExpiresAt);
        Assert.Null(created.RevokedAt);

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(15));

        ApiTokenSummary? touched = await store.ValidateAndTouchByHashAsync("hash-active-1", ct);
        Assert.NotNull(touched);
        Assert.Equal(tokenId, touched.TokenId);
        Assert.Equal("user-1", touched.UserId);
        Assert.Equal("CI Runner", touched.Name);
        Assert.Equal(_defaultScopes, touched.Scopes);
        Assert.Equal(_fixedNow, touched.CreatedAt);
        Assert.Equal(_fixedNow.AddMinutes(15), touched.LastUsedAt);
        Assert.Equal(expiresAt, touched.ExpiresAt);
        Assert.Null(touched.RevokedAt);
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task Create_DefensivelyCopiesScopes(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IApiTokenStore store = harness.Store;

        List<string> scopes = ["tasks:read"];
        _ = await store.CreateAsync(Guid.CreateVersion7(), "hash-copy", "user-1", "Copy Test", scopes, expiresAt: null, ct);
        scopes.Add("admin:all");

        ApiTokenSummary? loaded = await store.ValidateAndTouchByHashAsync("hash-copy", ct);
        Assert.NotNull(loaded);
        Assert.Equal(["tasks:read"], loaded.Scopes);
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task ValidateAndTouch_ReturnsNullWhenExpiredAndSupportsNonExpiringTokens(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IApiTokenStore store = harness.Store;

        _ = await store.CreateAsync(
            Guid.CreateVersion7(),
            "hash-expiring",
            "user-1",
            "Short-lived",
            _defaultScopes,
            _fixedNow.AddMinutes(30),
            ct);

        _ = await store.CreateAsync(
            Guid.CreateVersion7(),
            "hash-permanent",
            "user-1",
            "Non-expiring",
            _defaultScopes,
            expiresAt: null,
            ct);

        Assert.NotNull(await store.ValidateAndTouchByHashAsync("hash-expiring", ct));
        Assert.NotNull(await store.ValidateAndTouchByHashAsync("hash-permanent", ct));

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(30));
        Assert.Null(await store.ValidateAndTouchByHashAsync("hash-expiring", ct));
        Assert.NotNull(await store.ValidateAndTouchByHashAsync("hash-permanent", ct));

        harness.TimeProvider.Advance(TimeSpan.FromDays(365));
        Assert.NotNull(await store.ValidateAndTouchByHashAsync("hash-permanent", ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task RevokeById_RevokesOnceAndBlocksSubsequentValidation(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IApiTokenStore store = harness.Store;

        Assert.False(await store.RevokeByIdAsync(Guid.CreateVersion7(), ct));

        Guid tokenId = Guid.CreateVersion7();
        _ = await store.CreateAsync(tokenId, "hash-rev", "user-1", "Revocable", _defaultScopes, _fixedNow.AddHours(1), ct);

        Assert.True(await store.RevokeByIdAsync(tokenId, ct));
        Assert.False(await store.RevokeByIdAsync(tokenId, ct));
        Assert.Null(await store.ValidateAndTouchByHashAsync("hash-rev", ct));
        Assert.Empty(await store.ListActiveAsync("user-1", limit: 10, ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task RevokeAllForUser_RevokesOnlyActiveTokensForTargetUser(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IApiTokenStore store = harness.Store;

        _ = await store.CreateAsync(Guid.CreateVersion7(), "hash-a1", "alice", "A1", _defaultScopes, _fixedNow.AddHours(2), ct);
        _ = await store.CreateAsync(Guid.CreateVersion7(), "hash-a2", "alice", "A2", _defaultScopes, expiresAt: null, ct);
        _ = await store.CreateAsync(Guid.CreateVersion7(), "hash-a-exp", "alice", "A-Exp", _defaultScopes, _fixedNow.AddMinutes(5), ct);
        _ = await store.CreateAsync(Guid.CreateVersion7(), "hash-b1", "bob", "B1", _defaultScopes, _fixedNow.AddHours(2), ct);

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(10));

        int revoked = await store.RevokeAllForUserAsync("alice", ct);
        Assert.Equal(2, revoked);
        Assert.Equal(0, await store.RevokeAllForUserAsync("alice", ct));

        Assert.Null(await store.ValidateAndTouchByHashAsync("hash-a1", ct));
        Assert.Null(await store.ValidateAndTouchByHashAsync("hash-a2", ct));
        Assert.NotNull(await store.ValidateAndTouchByHashAsync("hash-b1", ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task ListActive_FiltersByUserAppliesLimitOrdersNewestFirstAndHidesExpiredAndRevoked(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IApiTokenStore store = harness.Store;

        Guid oldest = Guid.CreateVersion7();
        _ = await store.CreateAsync(oldest, "hash-1", "alice", "First", ["tasks:read"], _fixedNow.AddHours(3), ct);

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(5));
        Guid middle = Guid.CreateVersion7();
        _ = await store.CreateAsync(middle, "hash-2", "bob", "Second", ["tasks:write"], _fixedNow.AddHours(3), ct);

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(5));
        Guid newest = Guid.CreateVersion7();
        _ = await store.CreateAsync(newest, "hash-3", "alice", "Third", ["*"], expiresAt: null, ct);

        Guid revokedId = Guid.CreateVersion7();
        _ = await store.CreateAsync(revokedId, "hash-4", "alice", "Revoked", ["tasks:read"], _fixedNow.AddHours(3), ct);
        _ = await store.RevokeByIdAsync(revokedId, ct);

        _ = await store.CreateAsync(Guid.CreateVersion7(), "hash-5", "alice", "Expired", ["tasks:read"], _fixedNow.AddMinutes(1), ct);

        IReadOnlyList<ApiTokenSummary> allActive = await store.ListActiveAsync(userId: null, limit: 10, ct);
        Assert.Equal([newest, middle, oldest], allActive.Select(static t => t.TokenId));

        IReadOnlyList<ApiTokenSummary> limited = await store.ListActiveAsync(userId: null, limit: 2, ct);
        Assert.Equal([newest, middle], limited.Select(static t => t.TokenId));

        IReadOnlyList<ApiTokenSummary> aliceOnly = await store.ListActiveAsync(userId: "alice", limit: 10, ct);
        Assert.Equal([newest, oldest], aliceOnly.Select(static t => t.TokenId));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task PruneExpired_DeletesExpiredAndRevokedTokensOnly(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IApiTokenStore store = harness.Store;

        Guid activeId = Guid.CreateVersion7();
        Guid revokedId = Guid.CreateVersion7();

        _ = await store.CreateAsync(activeId, "hash-keep", "alice", "Keep", _defaultScopes, _fixedNow.AddHours(2), ct);
        _ = await store.CreateAsync(Guid.CreateVersion7(), "hash-perm", "alice", "Permanent", _defaultScopes, expiresAt: null, ct);
        _ = await store.CreateAsync(revokedId, "hash-rev", "alice", "Rev", _defaultScopes, _fixedNow.AddHours(2), ct);
        _ = await store.CreateAsync(Guid.CreateVersion7(), "hash-exp", "alice", "Exp", _defaultScopes, _fixedNow.AddMinutes(5), ct);

        _ = await store.RevokeByIdAsync(revokedId, ct);
        harness.TimeProvider.Advance(TimeSpan.FromMinutes(10));

        int pruned = await store.PruneExpiredAsync(ct);
        Assert.Equal(2, pruned);
        Assert.Equal(0, await store.PruneExpiredAsync(ct));

        IReadOnlyList<ApiTokenSummary> remaining = await store.ListActiveAsync(userId: null, limit: 10, ct);
        Assert.Equal(2, remaining.Count);
        Assert.Contains(remaining, t => t.TokenId == activeId);
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task BadInput_RejectsInvalidArguments(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IApiTokenStore store = harness.Store;

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.CreateAsync(Guid.Empty, "hash", "user-1", "Name", _defaultScopes, null, ct));

        foreach (string blank in _blankValues)
        {
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.CreateAsync(Guid.CreateVersion7(), blank, "user-1", "Name", _defaultScopes, null, ct));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.CreateAsync(Guid.CreateVersion7(), "hash", blank, "Name", _defaultScopes, null, ct));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.CreateAsync(Guid.CreateVersion7(), "hash", "user-1", blank, _defaultScopes, null, ct));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.ValidateAndTouchByHashAsync(blank, ct));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.RevokeAllForUserAsync(blank, ct));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.ListActiveAsync(blank, 10, ct));
        }

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.CreateAsync(Guid.CreateVersion7(), "hash", "user-1", "Name", ["bad scope"], null, ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.CreateAsync(Guid.CreateVersion7(), "hash", "user-1", new string('a', 129), _defaultScopes, null, ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.RevokeByIdAsync(Guid.Empty, ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.ListActiveAsync(null, 0, ct));
    }

    private static async Task<StoreHarness> CreateStoreAsync(string storeKind, CancellationToken cancellationToken)
    {
        FakeTimeProvider timeProvider = new(_fixedNow);

        if (string.Equals(storeKind, _inMemoryStore, StringComparison.Ordinal))
        {
            InMemoryApiTokenStore inMemory = new(timeProvider);
            await inMemory.EnsureSchemaAsync(cancellationToken);
            return new StoreHarness(inMemory, timeProvider, database: null);
        }

        KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        PostgresApiTokenStore postgres = new(database.ConnectionString, timeProvider, useClientClock: true);
        await postgres.EnsureSchemaAsync(cancellationToken);
        return new StoreHarness(postgres, timeProvider, database);
    }

    private static string GetAdminConnectionString() =>
        Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL") ?? _defaultPostgresConnectionString;

    private sealed class StoreHarness(
        IApiTokenStore store,
        FakeTimeProvider timeProvider,
        KernPostgresTestDatabase? database) : IAsyncDisposable
    {
        public IApiTokenStore Store { get; } = store;

        public FakeTimeProvider TimeProvider { get; } = timeProvider;

        public async ValueTask DisposeAsync()
        {
            if (Store is IAsyncDisposable disposableStore)
            {
                await disposableStore.DisposeAsync();
            }

            if (database is not null)
            {
                await database.DisposeAsync();
            }
        }
    }
}
