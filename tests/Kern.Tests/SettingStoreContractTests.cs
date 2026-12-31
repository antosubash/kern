using Kern.Core;
using Kern.Core.Settings;
using Kern.Data.Settings;
using Kern.Data.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class SettingStoreContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _memoryDriver = "in-memory";
    private const string _postgresDriver = "postgres";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(_memoryDriver)]
    [InlineData(_postgresDriver)]
    public async Task CrudOptimisticConcurrencyAndScopeFiltering_RoundTripsCleanly(string driver)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(driver, ct);
        ISettingStore store = harness.Store;
        Assert.Equal(driver, store.DriverName);

        Assert.Null(await store.GetAsync("app.site_name", SettingScope.Global, string.Empty, ct));
        Assert.Empty(await store.ListAsync(cancellationToken: ct));

        // Insert with expectedVersion = 0 succeeds -> version 1
        SettingWriteResult v1 = await store.SetAsync(
            "app.site_name",
            SettingScope.Global,
            string.Empty,
            "\"Kern\"",
            isEncrypted: false,
            expectedVersion: 0,
            updatedByHash: "hash-1",
            ct);
        Assert.True(v1.Succeeded);
        Assert.Equal(1, v1.Version);

        // Stale expectedVersion = 0 returns Conflict with currentVersion = 1
        SettingWriteResult conflict0 = await store.SetAsync(
            "app.site_name",
            SettingScope.Global,
            string.Empty,
            "\"Stale\"",
            isEncrypted: false,
            expectedVersion: 0,
            updatedByHash: null,
            ct);
        Assert.Equal(SettingWriteStatus.Conflict, conflict0.Status);
        Assert.Equal(1, conflict0.Version);

        // CAS update with expectedVersion = 1 succeeds -> version 2
        harness.TimeProvider.Advance(TimeSpan.FromMinutes(3));
        SettingWriteResult v2 = await store.SetAsync(
            "app.site_name",
            SettingScope.Global,
            string.Empty,
            "\"Kern Pro\"",
            isEncrypted: false,
            expectedVersion: 1,
            updatedByHash: "hash-2",
            ct);
        Assert.True(v2.Succeeded);
        Assert.Equal(2, v2.Version);

        SettingRecord? loaded = await store.GetAsync("app.site_name", SettingScope.Global, string.Empty, ct);
        Assert.NotNull(loaded);
        Assert.Equal("\"Kern Pro\"", loaded.ValueJson);
        Assert.Equal(2, loaded.Version);
        Assert.Equal("hash-2", loaded.UpdatedByHash);
        Assert.Equal(_fixedNow.AddMinutes(3), loaded.UpdatedAt);

        // User-scoped setting coexists with global setting
        SettingWriteResult userSaved = await store.SetAsync(
            "tasks.page_size",
            SettingScope.User,
            "user-1",
            "50",
            isEncrypted: false,
            expectedVersion: null,
            updatedByHash: null,
            ct);
        Assert.True(userSaved.Succeeded);

        Assert.Single(await store.ListAsync(SettingScope.Global, string.Empty, ct));
        Assert.Single(await store.ListAsync(SettingScope.User, "user-1", ct));
        Assert.Equal(2, (await store.ListAsync(cancellationToken: ct)).Count);

        Assert.True(await store.DeleteAsync("app.site_name", SettingScope.Global, string.Empty, ct));
        Assert.False(await store.DeleteAsync("app.site_name", SettingScope.Global, string.Empty, ct));
    }

    [Theory]
    [InlineData(_memoryDriver)]
    [InlineData(_postgresDriver)]
    public async Task BadInputs_AreRejectedExplicitly(string driver)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(driver, ct);
        ISettingStore store = harness.Store;

        await Assert.ThrowsAsync<ArgumentException>(() => store.GetAsync("BadKey", SettingScope.Global, string.Empty, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.GetAsync("app.key", SettingScope.Global, "non-empty", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.GetAsync("app.key", SettingScope.User, "   ", ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.SetAsync("app.key", SettingScope.Global, string.Empty, "\"v\"", false, expectedVersion: -1, null, ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.SetAsync("app.key", SettingScope.Global, string.Empty, new string('x', KernSettingsValidation.MaxValueJsonBytes + 1), false, null, null, ct));
    }

    [Fact]
    public void Validator_RejectsInvalidPostgresConnectionStringWithoutEchoingPassword()
    {
        KernSettingsOptions options = new()
        {
            PostgresConnectionString = "Host=;Password=super-secret-settings-pass",
        };

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernSettingsValidator.Validate(options));
        Assert.NotEmpty(ex.Errors);
        Assert.DoesNotContain(ex.Errors, static e => e.Contains("super-secret-settings-pass", StringComparison.Ordinal));
    }

    private static async Task<StoreHarness> CreateStoreAsync(string driver, CancellationToken ct)
    {
        FakeTimeProvider timeProvider = new(_fixedNow);
        if (string.Equals(driver, _memoryDriver, StringComparison.Ordinal))
        {
            InMemorySettingStore memory = new(timeProvider);
            await memory.EnsureSchemaAsync(ct);
            return new StoreHarness(memory, timeProvider, database: null);
        }

        KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(GetAdminConnectionString(), cancellationToken: ct);
        PostgresSettingStore postgres = new(database.ConnectionString, timeProvider, useClientClock: true);
        await postgres.EnsureSchemaAsync(ct);
        return new StoreHarness(postgres, timeProvider, database);
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }

    private sealed class StoreHarness(
        ISettingStore store,
        FakeTimeProvider timeProvider,
        KernPostgresTestDatabase? database) : IAsyncDisposable
    {
        public ISettingStore Store { get; } = store;

        public FakeTimeProvider TimeProvider { get; } = timeProvider;

        public async ValueTask DisposeAsync()
        {
            if (Store is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync();
            }

            if (database is not null)
            {
                await database.DisposeAsync();
            }
        }
    }
}
