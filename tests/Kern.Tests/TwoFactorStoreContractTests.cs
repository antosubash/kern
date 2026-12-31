using Kern.Auth;
using Kern.Auth.Stores;
using Kern.Data.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class TwoFactorStoreContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly DateTimeOffset _start = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [MemberData(nameof(Drivers))]
    public async Task TotpLifecycle_EnforcesReplayProtectionAndAtomicEnable(string driver)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TwoFactorHarness harness = await CreateHarnessAsync(driver, ct);
        ITwoFactorStore store = harness.Store;

        Assert.Null(await store.GetTotpAsync("user-1", ct));
        Assert.False(await store.EnableTotpAsync("user-1", 100, [Hash("AAAA-BBBB-CCCC-DDDD")], ct));

        await store.UpsertPendingTotpAsync("user-1", "protected-secret-1", ct);
        TotpRecord? pending = await store.GetTotpAsync("user-1", ct);
        Assert.NotNull(pending);
        Assert.False(pending.IsEnabled);
        Assert.Equal("protected-secret-1", pending.ProtectedSecret);

        // Pending enrollment can be overwritten before confirmation.
        await store.UpsertPendingTotpAsync("user-1", "protected-secret-2", ct);
        TotpRecord? overwritten = await store.GetTotpAsync("user-1", ct);
        Assert.NotNull(overwritten);
        Assert.Equal("protected-secret-2", overwritten.ProtectedSecret);

        string[] hashes = [Hash("ABCD-EFGH-JKLM-NPQR"), Hash("STUV-WXYZ-2345-6789")];
        Assert.True(await store.EnableTotpAsync("user-1", initialTimeStep: 500, hashes, ct));
        Assert.False(await store.EnableTotpAsync("user-1", initialTimeStep: 501, hashes, ct));

        // Cannot overwrite an already-enabled factor.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.UpsertPendingTotpAsync("user-1", "attacker-secret", ct));

        // Strict replay protection: equal or older time step rejected; newer accepted.
        Assert.False(await store.TryRecordTotpTimeStepAsync("user-1", 500, ct));
        Assert.False(await store.TryRecordTotpTimeStepAsync("user-1", 499, ct));
        Assert.True(await store.TryRecordTotpTimeStepAsync("user-1", 501, ct));
        Assert.False(await store.TryRecordTotpTimeStepAsync("user-1", 501, ct));

        // Concurrent replay race: only one caller wins the same time step.
        bool[] race = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => store.TryRecordTotpTimeStepAsync("user-1", 502, ct)));
        Assert.Equal(1, race.Count(static won => won));
    }

    [Theory]
    [MemberData(nameof(Drivers))]
    public async Task RecoveryCodes_EnforcesSingleUseConcurrencyAndRegeneration(string driver)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TwoFactorHarness harness = await CreateHarnessAsync(driver, ct);
        ITwoFactorStore store = harness.Store;

        await store.UpsertPendingTotpAsync("user-2", "protected-secret", ct);
        string hash1 = Hash("AAAA-BBBB-CCCC-2222");
        string hash2 = Hash("DDDD-EEEE-FFFF-3333");
        Assert.True(await store.EnableTotpAsync("user-2", 100, [hash1, hash2], ct));
        Assert.Equal(2, await store.CountRemainingRecoveryCodesAsync("user-2", ct));

        // Wrong user cannot consume another user's recovery code.
        Assert.False(await store.ConsumeRecoveryCodeAsync("other-user", hash1, ct));

        // Concurrent single-use race: only one succeeds.
        bool[] race = await Task.WhenAll(
            Enumerable.Range(0, 6).Select(_ => store.ConsumeRecoveryCodeAsync("user-2", hash1, ct)));
        Assert.Equal(1, race.Count(static won => won));
        Assert.Equal(1, await store.CountRemainingRecoveryCodesAsync("user-2", ct));

        // Regeneration replaces old codes completely.
        string hash3 = Hash("GGGG-HHHH-JJJJ-4444");
        Assert.True(await store.ReplaceRecoveryCodesAsync("user-2", [hash3], ct));
        Assert.Equal(1, await store.CountRemainingRecoveryCodesAsync("user-2", ct));
        Assert.False(await store.ConsumeRecoveryCodeAsync("user-2", hash2, ct));
        Assert.True(await store.ConsumeRecoveryCodeAsync("user-2", hash3, ct));
        Assert.Equal(0, await store.CountRemainingRecoveryCodesAsync("user-2", ct));

        // Disable removes both TOTP row and recovery codes.
        Assert.True(await store.DisableTotpAsync("user-2", ct));
        Assert.False(await store.DisableTotpAsync("user-2", ct));
        Assert.Null(await store.GetTotpAsync("user-2", ct));
        Assert.Equal(0, await store.CountRemainingRecoveryCodesAsync("user-2", ct));
    }

    [Theory]
    [MemberData(nameof(Drivers))]
    public async Task BadInputs_AreRejected(string driver)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using TwoFactorHarness harness = await CreateHarnessAsync(driver, ct);
        ITwoFactorStore store = harness.Store;

        await Assert.ThrowsAsync<ArgumentException>(() => store.UpsertPendingTotpAsync(" ", "secret", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.UpsertPendingTotpAsync("user-1", " ", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.EnableTotpAsync("user-1", 1, [], ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ConsumeRecoveryCodeAsync("user-1", " ", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.GetTotpAsync("", ct));
    }

    public static TheoryData<string> Drivers => ["in-memory", "postgres"];

    private static string Hash(string code) => TotpCrypto.HashNormalizedRecoveryCode(code);

    private static async Task<TwoFactorHarness> CreateHarnessAsync(string driver, CancellationToken ct)
    {
        FakeTimeProvider timeProvider = new(_start);
        if (string.Equals(driver, "in-memory", StringComparison.Ordinal))
        {
            return new TwoFactorHarness(new InMemoryTwoFactorStore(timeProvider), database: null, disposable: null);
        }

        string admin = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL") ?? _defaultPostgresConnectionString;
        KernPostgresTestDatabase db = await KernPostgresTestDatabase.CreateAsync(admin, cancellationToken: ct);
        PostgresTwoFactorStore store = new(db.ConnectionString, timeProvider, useClientClock: true);
        await store.EnsureSchemaAsync(ct);
        return new TwoFactorHarness(store, db, store);
    }

    private sealed class TwoFactorHarness(
        ITwoFactorStore store,
        KernPostgresTestDatabase? database,
        IAsyncDisposable? disposable) : IAsyncDisposable
    {
        public ITwoFactorStore Store { get; } = store;

        public async ValueTask DisposeAsync()
        {
            if (disposable is not null)
            {
                await disposable.DisposeAsync();
            }

            if (database is not null)
            {
                await database.DisposeAsync();
            }
        }
    }
}
