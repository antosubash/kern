using Kern.Auth;
using Kern.Auth.Stores;
using Kern.Data.Testing;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class PasskeyStoreContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly DateTimeOffset _start = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [MemberData(nameof(Drivers))]
    public async Task PasskeyStore_EnforcesOwnershipAndMonotonicSignCount(string driver)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using PasskeyHarness harness = await CreateHarnessAsync(driver, ct);
        IPasskeyStore store = harness.Passkeys;

        byte[] credId = [1, 2, 3, 4, 5, 6, 7, 8];
        UserPasskeyInfo info = new(
            credId,
            [9, 10, 11],
            _start,
            signCount: 0,
            ["internal"],
            isUserVerified: true,
            isBackupEligible: true,
            isBackedUp: false,
            attestationObject: [12, 13],
            clientDataJson: [14, 15])
        {
            Name = "Laptop",
            Aaguid = [16, 17, 18, 19],
        };

        await store.AddOrUpdateAsync("user-a", info, ct);

        // Cross-user credential overwrite must be rejected.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.AddOrUpdateAsync("user-b", info, ct));

        // Wrong owner lookups/removals fail cleanly.
        Assert.Null(await store.FindAsync("user-b", credId, ct));
        Assert.False(await store.RemoveAsync("user-b", credId, ct));

        StoredPasskey? found = await store.FindByCredentialIdAsync(credId, ct);
        Assert.NotNull(found);
        Assert.Equal("user-a", found.UserId);
        Assert.Equal("Laptop", found.Info.Name);

        // Zero -> zero is permitted by WebAuthn for non-incrementing authenticators.
        Assert.True(await store.TryUpdateSignCountAsync("user-a", credId, 0, ct));
        // Non-zero progression succeeds, equal or regressed counters fail.
        Assert.True(await store.TryUpdateSignCountAsync("user-a", credId, 5, ct));
        Assert.False(await store.TryUpdateSignCountAsync("user-a", credId, 5, ct));
        Assert.False(await store.TryUpdateSignCountAsync("user-a", credId, 3, ct));
        Assert.False(await store.TryUpdateSignCountAsync("user-a", credId, 0, ct));

        // Concurrent signCount race: only one caller wins counter 6.
        bool[] race = await Task.WhenAll(
            Enumerable.Range(0, 6).Select(_ => store.TryUpdateSignCountAsync("user-a", credId, 6, ct)));
        Assert.Equal(1, race.Count(static won => won));

        IReadOnlyList<PasskeySummary> summaries = await store.ListSummariesAsync("user-a", ct);
        PasskeySummary summary = Assert.Single(summaries);
        Assert.Equal(6u, summary.SignCount);
        Assert.NotNull(summary.LastUsedAt);

        Assert.True(await store.RemoveAsync("user-a", credId, ct));
        Assert.False(await store.RemoveAsync("user-a", credId, ct));
    }

    [Theory]
    [MemberData(nameof(Drivers))]
    public async Task ChallengeStore_EnforcesSingleUsePurposeUserAndExpiry(string driver)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using PasskeyHarness harness = await CreateHarnessAsync(driver, ct);
        IPasskeyChallengeStore store = harness.Challenges;

        DateTimeOffset expiresAt = _start.AddMinutes(5);
        await store.CreateAsync(Guid.CreateVersion7(), "hash-att-1", PasskeyChallengePurposes.Attestation, "user-a", "{\"c\":1}", expiresAt, ct);

        // Wrong purpose and wrong user are rejected without consuming the challenge.
        Assert.Null(await store.ConsumeAsync("hash-att-1", PasskeyChallengePurposes.Assertion, "user-a", ct));
        Assert.Null(await store.ConsumeAsync("hash-att-1", PasskeyChallengePurposes.Attestation, "user-b", ct));

        // Concurrent consumption: exactly one wins.
        PasskeyChallengeRecord?[] race = await Task.WhenAll(
            Enumerable.Range(0, 6).Select(_ => store.ConsumeAsync("hash-att-1", PasskeyChallengePurposes.Attestation, "user-a", ct)));
        Assert.Equal(1, race.Count(static r => r is not null));

        // Replaying consumed challenge fails.
        Assert.Null(await store.ConsumeAsync("hash-att-1", PasskeyChallengePurposes.Attestation, "user-a", ct));

        // Expired challenge fails and is pruned.
        await store.CreateAsync(Guid.CreateVersion7(), "hash-exp-1", PasskeyChallengePurposes.Assertion, null, "{\"c\":2}", expiresAt, ct);
        harness.TimeProvider.Advance(TimeSpan.FromMinutes(6));
        Assert.Null(await store.ConsumeAsync("hash-exp-1", PasskeyChallengePurposes.Assertion, null, ct));
        Assert.Equal(2, await store.PruneExpiredAsync(ct));
    }

    [Theory]
    [MemberData(nameof(Drivers))]
    public async Task BadInputs_AreRejected(string driver)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using PasskeyHarness harness = await CreateHarnessAsync(driver, ct);

        await Assert.ThrowsAsync<ArgumentException>(() => harness.Passkeys.FindAsync(" ", [1, 2], ct));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Passkeys.FindAsync("user-a", [], ct));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Passkeys.FindAsync("user-a", new byte[1025], ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.Challenges.CreateAsync(Guid.Empty, "h", PasskeyChallengePurposes.Assertion, null, "{}", _start, ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            harness.Challenges.CreateAsync(Guid.CreateVersion7(), "h", "unknown", null, "{}", _start, ct));
    }

    public static TheoryData<string> Drivers => ["in-memory", "postgres"];

    private static async Task<PasskeyHarness> CreateHarnessAsync(string driver, CancellationToken ct)
    {
        FakeTimeProvider timeProvider = new(_start);
        if (string.Equals(driver, "in-memory", StringComparison.Ordinal))
        {
            return new PasskeyHarness(
                new InMemoryPasskeyStore(timeProvider),
                new InMemoryPasskeyChallengeStore(timeProvider),
                timeProvider,
                null,
                null,
                null);
        }

        string admin = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL") ?? _defaultPostgresConnectionString;
        KernPostgresTestDatabase db = await KernPostgresTestDatabase.CreateAsync(admin, cancellationToken: ct);
        PostgresPasskeyStore passkeys = new(db.ConnectionString, timeProvider, useClientClock: true);
        PostgresPasskeyChallengeStore challenges = new(db.ConnectionString, timeProvider, useClientClock: true);
        await passkeys.EnsureSchemaAsync(ct);
        await challenges.EnsureSchemaAsync(ct);
        return new PasskeyHarness(passkeys, challenges, timeProvider, db, passkeys, challenges);
    }

    private sealed class PasskeyHarness(
        IPasskeyStore passkeys,
        IPasskeyChallengeStore challenges,
        FakeTimeProvider timeProvider,
        KernPostgresTestDatabase? database,
        IAsyncDisposable? d1,
        IAsyncDisposable? d2) : IAsyncDisposable
    {
        public IPasskeyStore Passkeys { get; } = passkeys;
        public IPasskeyChallengeStore Challenges { get; } = challenges;
        public FakeTimeProvider TimeProvider { get; } = timeProvider;

        public async ValueTask DisposeAsync()
        {
            if (d1 is not null)
            {
                await d1.DisposeAsync();
            }

            if (d2 is not null)
            {
                await d2.DisposeAsync();
            }

            if (database is not null)
            {
                await database.DisposeAsync();
            }
        }
    }
}
