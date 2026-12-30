using Kern.Auth;
using Kern.Auth.Stores;
using Kern.Data.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class AuthTokenStoreContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _inMemoryStore = "in-memory";
    private const string _postgresStore = "postgres";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] _blankValues = ["", "   "];

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task CreateAndConsume_ConsumesOnceAndReturnsNullForUnknownOrReplay(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAuthTokenStore store = harness.Store;

        Assert.Null(await store.ConsumeByHashAsync("hash-missing", AuthTokenPurposes.EmailVerify, ct));

        Guid tokenId = Guid.CreateVersion7();
        DateTimeOffset expiresAt = _fixedNow.AddHours(1);

        AuthTokenRecord created = await store.CreateAsync(
            tokenId,
            "hash-ev-1",
            "user-1",
            AuthTokenPurposes.EmailVerify,
            expiresAt,
            ct);

        Assert.Equal(tokenId, created.TokenId);
        Assert.Equal("user-1", created.UserId);
        Assert.Equal(AuthTokenPurposes.EmailVerify, created.Purpose);
        Assert.Equal(_fixedNow, created.CreatedAt);
        Assert.Equal(expiresAt, created.ExpiresAt);
        Assert.Null(created.ConsumedAt);

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(10));

        AuthTokenRecord? consumed = await store.ConsumeByHashAsync("hash-ev-1", AuthTokenPurposes.EmailVerify, ct);
        Assert.NotNull(consumed);
        Assert.Equal(tokenId, consumed.TokenId);
        Assert.Equal("user-1", consumed.UserId);
        Assert.Equal(AuthTokenPurposes.EmailVerify, consumed.Purpose);
        Assert.Equal(_fixedNow.AddMinutes(10), consumed.ConsumedAt);

        Assert.Null(await store.ConsumeByHashAsync("hash-ev-1", AuthTokenPurposes.EmailVerify, ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task ConsumeByHash_RejectsCrossPurposeConfusionAndLeavesTokenUsableForIntendedPurpose(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAuthTokenStore store = harness.Store;

        _ = await store.CreateAsync(
            Guid.CreateVersion7(),
            "hash-ev-only",
            "user-1",
            AuthTokenPurposes.EmailVerify,
            _fixedNow.AddHours(1),
            ct);

        _ = await store.CreateAsync(
            Guid.CreateVersion7(),
            "hash-pr-only",
            "user-1",
            AuthTokenPurposes.PasswordReset,
            _fixedNow.AddHours(1),
            ct);

        Assert.Null(await store.ConsumeByHashAsync("hash-ev-only", AuthTokenPurposes.PasswordReset, ct));
        Assert.Null(await store.ConsumeByHashAsync("hash-pr-only", AuthTokenPurposes.EmailVerify, ct));

        Assert.NotNull(await store.ConsumeByHashAsync("hash-ev-only", AuthTokenPurposes.EmailVerify, ct));
        Assert.NotNull(await store.ConsumeByHashAsync("hash-pr-only", AuthTokenPurposes.PasswordReset, ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task ConsumeByHash_ReturnsNullAtOrAfterExpiry(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAuthTokenStore store = harness.Store;

        _ = await store.CreateAsync(
            Guid.CreateVersion7(),
            "hash-expiring",
            "user-1",
            AuthTokenPurposes.PasswordReset,
            _fixedNow.AddMinutes(30),
            ct);

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(30));

        Assert.Null(await store.ConsumeByHashAsync("hash-expiring", AuthTokenPurposes.PasswordReset, ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task ConsumeByHash_ConcurrentAttempts_AllowsExactlyOneWinner(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAuthTokenStore store = harness.Store;

        _ = await store.CreateAsync(
            Guid.CreateVersion7(),
            "hash-race",
            "alice",
            AuthTokenPurposes.PasswordReset,
            _fixedNow.AddHours(1),
            ct);

        Task<AuthTokenRecord?>[] attempts = [.. Enumerable
            .Range(0, 12)
            .Select(_ => store.ConsumeByHashAsync("hash-race", AuthTokenPurposes.PasswordReset, ct))];

        AuthTokenRecord?[] results = await Task.WhenAll(attempts);
        Assert.Single(results, static result => result is not null);
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task RevokeActiveForUser_InvalidatesOnlyMatchingUserAndPurpose(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAuthTokenStore store = harness.Store;

        _ = await store.CreateAsync(Guid.CreateVersion7(), "hash-a-pr-1", "alice", AuthTokenPurposes.PasswordReset, _fixedNow.AddHours(1), ct);
        _ = await store.CreateAsync(Guid.CreateVersion7(), "hash-a-pr-2", "alice", AuthTokenPurposes.PasswordReset, _fixedNow.AddHours(2), ct);
        _ = await store.CreateAsync(Guid.CreateVersion7(), "hash-a-pr-exp", "alice", AuthTokenPurposes.PasswordReset, _fixedNow.AddMinutes(5), ct);
        _ = await store.CreateAsync(Guid.CreateVersion7(), "hash-a-ev", "alice", AuthTokenPurposes.EmailVerify, _fixedNow.AddHours(1), ct);
        _ = await store.CreateAsync(Guid.CreateVersion7(), "hash-b-pr", "bob", AuthTokenPurposes.PasswordReset, _fixedNow.AddHours(1), ct);

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(10));

        int revoked = await store.RevokeActiveForUserAsync("alice", AuthTokenPurposes.PasswordReset, ct);
        Assert.Equal(2, revoked);
        Assert.Equal(0, await store.RevokeActiveForUserAsync("alice", AuthTokenPurposes.PasswordReset, ct));

        Assert.Null(await store.ConsumeByHashAsync("hash-a-pr-1", AuthTokenPurposes.PasswordReset, ct));
        Assert.Null(await store.ConsumeByHashAsync("hash-a-pr-2", AuthTokenPurposes.PasswordReset, ct));
        Assert.NotNull(await store.ConsumeByHashAsync("hash-a-ev", AuthTokenPurposes.EmailVerify, ct));
        Assert.NotNull(await store.ConsumeByHashAsync("hash-b-pr", AuthTokenPurposes.PasswordReset, ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task PruneExpired_DeletesConsumedAndExpiredOnly(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAuthTokenStore store = harness.Store;

        _ = await store.CreateAsync(Guid.CreateVersion7(), "hash-keep", "alice", AuthTokenPurposes.EmailVerify, _fixedNow.AddHours(2), ct);
        _ = await store.CreateAsync(Guid.CreateVersion7(), "hash-consumed", "alice", AuthTokenPurposes.PasswordReset, _fixedNow.AddHours(2), ct);
        _ = await store.CreateAsync(Guid.CreateVersion7(), "hash-expired", "bob", AuthTokenPurposes.PasswordReset, _fixedNow.AddMinutes(5), ct);

        Assert.NotNull(await store.ConsumeByHashAsync("hash-consumed", AuthTokenPurposes.PasswordReset, ct));
        harness.TimeProvider.Advance(TimeSpan.FromMinutes(10));

        int pruned = await store.PruneExpiredAsync(ct);
        Assert.Equal(2, pruned);
        Assert.Equal(0, await store.PruneExpiredAsync(ct));

        Assert.NotNull(await store.ConsumeByHashAsync("hash-keep", AuthTokenPurposes.EmailVerify, ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task CreateAsync_RejectsDuplicateHashAndDuplicateId(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAuthTokenStore store = harness.Store;

        Guid tokenId = Guid.CreateVersion7();
        _ = await store.CreateAsync(tokenId, "hash-dup", "alice", AuthTokenPurposes.EmailVerify, _fixedNow.AddHours(1), ct);

        _ = await Assert.ThrowsAnyAsync<Exception>(() =>
            store.CreateAsync(Guid.CreateVersion7(), "hash-dup", "alice", AuthTokenPurposes.EmailVerify, _fixedNow.AddHours(1), ct));

        _ = await Assert.ThrowsAnyAsync<Exception>(() =>
            store.CreateAsync(tokenId, "hash-other", "alice", AuthTokenPurposes.EmailVerify, _fixedNow.AddHours(1), ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task BadInput_RejectsInvalidArgumentsWithoutEchoingSecretPurpose(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IAuthTokenStore store = harness.Store;

        const string secretPurposeSentinel = "kern_pr_SECRET_PURPOSE_DO_NOT_ECHO";

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.CreateAsync(Guid.Empty, "hash", "user-1", AuthTokenPurposes.EmailVerify, _fixedNow.AddHours(1), ct));

        foreach (string blank in _blankValues)
        {
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.CreateAsync(Guid.CreateVersion7(), blank, "user-1", AuthTokenPurposes.EmailVerify, _fixedNow.AddHours(1), ct));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.CreateAsync(Guid.CreateVersion7(), "hash", blank, AuthTokenPurposes.EmailVerify, _fixedNow.AddHours(1), ct));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.CreateAsync(Guid.CreateVersion7(), "hash", "user-1", blank, _fixedNow.AddHours(1), ct));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.ConsumeByHashAsync(blank, AuthTokenPurposes.EmailVerify, ct));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.ConsumeByHashAsync("hash", blank, ct));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.RevokeActiveForUserAsync(blank, AuthTokenPurposes.EmailVerify, ct));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                store.RevokeActiveForUserAsync("user-1", blank, ct));
        }

        ArgumentException createEx = await Assert.ThrowsAsync<ArgumentException>(() =>
            store.CreateAsync(Guid.CreateVersion7(), "hash", "user-1", secretPurposeSentinel, _fixedNow.AddHours(1), ct));
        Assert.DoesNotContain(secretPurposeSentinel, createEx.Message, StringComparison.Ordinal);

        ArgumentException consumeEx = await Assert.ThrowsAsync<ArgumentException>(() =>
            store.ConsumeByHashAsync("hash", secretPurposeSentinel, ct));
        Assert.DoesNotContain(secretPurposeSentinel, consumeEx.Message, StringComparison.Ordinal);

        ArgumentException revokeEx = await Assert.ThrowsAsync<ArgumentException>(() =>
            store.RevokeActiveForUserAsync("user-1", secretPurposeSentinel, ct));
        Assert.DoesNotContain(secretPurposeSentinel, revokeEx.Message, StringComparison.Ordinal);
    }

    private static async Task<StoreHarness> CreateStoreAsync(string storeKind, CancellationToken cancellationToken)
    {
        FakeTimeProvider timeProvider = new(_fixedNow);

        if (string.Equals(storeKind, _inMemoryStore, StringComparison.Ordinal))
        {
            InMemoryAuthTokenStore inMemory = new(timeProvider);
            await inMemory.EnsureSchemaAsync(cancellationToken);
            return new StoreHarness(inMemory, timeProvider, database: null);
        }

        KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        PostgresAuthTokenStore postgres = new(database.ConnectionString, timeProvider, useClientClock: true);
        await postgres.EnsureSchemaAsync(cancellationToken);
        return new StoreHarness(postgres, timeProvider, database);
    }

    private static string GetAdminConnectionString() =>
        Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL") ?? _defaultPostgresConnectionString;

    private sealed class StoreHarness(
        IAuthTokenStore store,
        FakeTimeProvider timeProvider,
        KernPostgresTestDatabase? database) : IAsyncDisposable
    {
        public IAuthTokenStore Store { get; } = store;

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
