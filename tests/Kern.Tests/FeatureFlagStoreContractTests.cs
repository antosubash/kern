using Kern.Core.Features;
using Kern.Data.Features;
using Kern.Data.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class FeatureFlagStoreContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _memoryDriver = "in-memory";
    private const string _postgresDriver = "postgres";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(_memoryDriver)]
    [InlineData(_postgresDriver)]
    public async Task CrudAndNormalization_RoundTripsCleanly(string driver)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(driver, ct);
        IFeatureFlagStore store = harness.Store;
        Assert.Equal(driver, store.DriverName);

        Assert.Empty(await store.ListAsync(ct));
        Assert.Null(await store.GetAsync("tasks.beta-banner", ct));

        FeatureFlagDefinition created = new(
            Name: "tasks.beta-banner",
            Enabled: true,
            Percentage: 25,
            AllowedUsers: ["user-b", "user-a", "user-b"],
            AllowedRoles: ["Beta", "Admin", "Beta"],
            Description: "Shows the beta banner.",
            UpdatedAt: _fixedNow);

        await store.SetAsync(created, ct);

        FeatureFlagDefinition? loaded = await store.GetAsync("tasks.beta-banner", ct);
        Assert.NotNull(loaded);
        Assert.Equal("tasks.beta-banner", loaded.Name);
        Assert.True(loaded.Enabled);
        Assert.Equal(25, loaded.Percentage);
        Assert.Equal(["user-a", "user-b"], loaded.AllowedUsers);
        Assert.Equal(["Admin", "Beta"], loaded.AllowedRoles);
        Assert.Equal("Shows the beta banner.", loaded.Description);
        Assert.Equal(_fixedNow, loaded.UpdatedAt);

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(5));

        FeatureFlagDefinition updated = loaded with
        {
            Enabled = false,
            Percentage = 0,
            AllowedUsers = [],
            AllowedRoles = [],
            Description = null,
        };
        await store.SetAsync(updated, ct);

        FeatureFlagDefinition? reloaded = await store.GetAsync("tasks.beta-banner", ct);
        Assert.NotNull(reloaded);
        Assert.False(reloaded.Enabled);
        Assert.Equal(0, reloaded.Percentage);
        Assert.Empty(reloaded.AllowedUsers);
        Assert.Empty(reloaded.AllowedRoles);
        Assert.Null(reloaded.Description);
        Assert.Equal(_fixedNow.AddMinutes(5), reloaded.UpdatedAt);

        FeatureFlagDefinition second = new("api.experimental", true, 100, [], [], "Experimental API", _fixedNow);
        await store.SetAsync(second, ct);

        IReadOnlyList<FeatureFlagDefinition> all = await store.ListAsync(ct);
        Assert.Equal(["api.experimental", "tasks.beta-banner"], [.. all.Select(static f => f.Name)]);

        Assert.True(await store.DeleteAsync("api.experimental", ct));
        Assert.False(await store.DeleteAsync("api.experimental", ct));
        Assert.Null(await store.GetAsync("api.experimental", ct));
    }

    [Theory]
    [InlineData(_memoryDriver)]
    [InlineData(_postgresDriver)]
    public async Task BadInputs_AreRejectedLoudly(string driver)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(driver, ct);
        IFeatureFlagStore store = harness.Store;

        await Assert.ThrowsAsync<ArgumentException>(() => store.GetAsync("", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.GetAsync("UpperCase", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.GetAsync("has spaces", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.GetAsync(new string('a', 129), ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.DeleteAsync("1starts-with-digit", ct));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.SetAsync(new FeatureFlagDefinition("pct.neg", true, -1, [], [], null, _fixedNow), ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.SetAsync(new FeatureFlagDefinition("pct.over", true, 101, [], [], null, _fixedNow), ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.SetAsync(new FeatureFlagDefinition("user.blank", true, 10, ["  "], [], null, _fixedNow), ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.SetAsync(new FeatureFlagDefinition("user.ctrl", true, 10, ["a\nb"], [], null, _fixedNow), ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.SetAsync(new FeatureFlagDefinition("role.space", true, 10, [], ["bad role"], null, _fixedNow), ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.SetAsync(new FeatureFlagDefinition("desc.long", true, 10, [], [], new string('x', 513), _fixedNow), ct));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.SetAsync(new FeatureFlagDefinition("desc.ctrl", true, 10, [], [], "line1\nline2", _fixedNow), ct));

        string[] tooManyUsers = [.. Enumerable.Range(0, KernFeatureFlagsConstants.MaxTargetEntries + 1).Select(static i => $"user-{i}")];
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.SetAsync(new FeatureFlagDefinition("users.many", true, 0, tooManyUsers, [], null, _fixedNow), ct));
    }

    private static async Task<StoreHarness> CreateStoreAsync(string driver, CancellationToken ct)
    {
        FakeTimeProvider timeProvider = new(_fixedNow);
        if (string.Equals(driver, _memoryDriver, StringComparison.Ordinal))
        {
            InMemoryFeatureFlagStore memory = new(timeProvider);
            await memory.EnsureSchemaAsync(ct);
            return new StoreHarness(memory, timeProvider, database: null);
        }

        KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(GetAdminConnectionString(), cancellationToken: ct);
        PostgresFeatureFlagStore postgres = new(database.ConnectionString, timeProvider, useClientClock: true);
        await postgres.EnsureSchemaAsync(ct);
        return new StoreHarness(postgres, timeProvider, database);
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }

    private sealed class StoreHarness(
        IFeatureFlagStore store,
        FakeTimeProvider timeProvider,
        KernPostgresTestDatabase? database) : IAsyncDisposable
    {
        public IFeatureFlagStore Store { get; } = store;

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
