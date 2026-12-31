using Kern.Core;
using Kern.Core.Permissions;
using Kern.Data.Permissions;
using Kern.Data.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class PermissionStoreContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _memoryDriver = "in-memory";
    private const string _postgresDriver = "postgres";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly KernPermission _tasksRead = new("tasks.read");
    private static readonly KernPermission _tasksWrite = new("tasks.write");
    private static readonly KernPermission _tasksDelete = new("tasks.delete");
    private static readonly KernPermission _settingsManage = new("settings.manage");
    private static readonly KernRole _adminRole = new("Admin");
    private static readonly KernRole _memberRole = new("Member");
    private static readonly KernRole _customRole = new("Auditor");

    [Theory]
    [InlineData(_memoryDriver)]
    [InlineData(_postgresDriver)]
    public async Task RoleCrudAndSystemProtection_RoundTripsCleanly(string driver)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(driver, ct);
        IPermissionStore store = harness.Store;
        Assert.Equal(driver, store.DriverName);

        Assert.Empty(await store.ListRolesAsync(ct));
        Assert.Null(await store.GetRoleAsync(_adminRole, ct));

        KernRoleDefinition admin = await store.UpsertRoleAsync(
            _adminRole,
            "Full access",
            isSystem: true,
            [_tasksWrite, _tasksRead, _tasksRead],
            ct);
        Assert.Equal(_adminRole, admin.Role);
        Assert.Equal("Full access", admin.Description);
        Assert.True(admin.IsSystem);
        Assert.Equal([_tasksRead, _tasksWrite], admin.Permissions);
        Assert.Equal(_fixedNow, admin.UpdatedAt);

        // System role cannot be deleted
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.DeleteRoleAsync(_adminRole, ct));

        // Grant and revoke single permissions on existing role
        harness.TimeProvider.Advance(TimeSpan.FromMinutes(2));
        Assert.True(await store.GrantRolePermissionAsync(_adminRole, _settingsManage, ct));
        Assert.False(await store.GrantRolePermissionAsync(_customRole, _tasksRead, ct));

        KernRoleDefinition? reloaded = await store.GetRoleAsync(_adminRole, ct);
        Assert.NotNull(reloaded);
        Assert.Equal([_settingsManage, _tasksRead, _tasksWrite], reloaded.Permissions);
        Assert.Equal(_fixedNow.AddMinutes(2), reloaded.UpdatedAt);

        Assert.True(await store.RevokeRolePermissionAsync(_adminRole, _tasksWrite, ct));
        Assert.False(await store.RevokeRolePermissionAsync(_adminRole, _tasksWrite, ct));

        // Custom role can be created and deleted (cascading user assignments)
        await store.UpsertRoleAsync(_customRole, "Read-only auditor", isSystem: false, [_tasksRead], ct);
        Assert.True(await store.AssignUserRoleAsync("user-audit", _customRole, ct));
        Assert.Equal([_customRole], await store.GetUserRolesAsync("user-audit", ct));

        Assert.True(await store.DeleteRoleAsync(_customRole, ct));
        Assert.False(await store.DeleteRoleAsync(_customRole, ct));
        Assert.Empty(await store.GetUserRolesAsync("user-audit", ct));
    }

    [Theory]
    [InlineData(_memoryDriver)]
    [InlineData(_postgresDriver)]
    public async Task EffectivePermissions_CombinesRolesAllowAndExplicitDeny(string driver)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(driver, ct);
        IPermissionStore store = harness.Store;

        await store.UpsertRoleAsync(_memberRole, "Standard member", isSystem: true, [_tasksRead, _tasksWrite], ct);
        await store.UpsertRoleAsync(_customRole, "Extra", isSystem: false, [_tasksDelete], ct);

        Assert.False(await store.AssignUserRoleAsync("user-1", _adminRole, ct));
        Assert.True(await store.AssignUserRoleAsync("user-1", _memberRole, ct));
        Assert.True(await store.AssignUserRoleAsync("user-1", _customRole, ct));
        Assert.Equal([_customRole, _memberRole], await store.GetUserRolesAsync("user-1", ct));

        await store.SetUserPermissionAsync("user-1", _settingsManage, PermissionEffect.Allow, ct);
        await store.SetUserPermissionAsync("user-1", _tasksWrite, PermissionEffect.Deny, ct);

        IReadOnlyList<KernPermission> effective = await store.GetUserEffectivePermissionsAsync("user-1", ct);
        Assert.Equal([_settingsManage, _tasksDelete, _tasksRead], effective);

        IReadOnlyList<UserPermissionGrant> direct = await store.GetUserDirectPermissionsAsync("user-1", ct);
        Assert.Equal(2, direct.Count);
        Assert.Contains(direct, static g => g.Permission == _settingsManage && g.Effect == PermissionEffect.Allow);
        Assert.Contains(direct, static g => g.Permission == _tasksWrite && g.Effect == PermissionEffect.Deny);

        // Removing deny restores role grant
        Assert.True(await store.RemoveUserPermissionAsync("user-1", _tasksWrite, ct));
        Assert.False(await store.RemoveUserPermissionAsync("user-1", _tasksWrite, ct));
        Assert.Contains(_tasksWrite, await store.GetUserEffectivePermissionsAsync("user-1", ct));

        // Removing role drops role permissions
        Assert.True(await store.RemoveUserRoleAsync("user-1", _customRole, ct));
        Assert.False(await store.RemoveUserRoleAsync("user-1", _customRole, ct));
        Assert.DoesNotContain(_tasksDelete, await store.GetUserEffectivePermissionsAsync("user-1", ct));
    }

    [Theory]
    [InlineData(_memoryDriver)]
    [InlineData(_postgresDriver)]
    public async Task BadInputs_AreRejectedExplicitly(string driver)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(driver, ct);
        IPermissionStore store = harness.Store;

        await Assert.ThrowsAsync<ArgumentException>(() => store.GetRoleAsync(default, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.AssignUserRoleAsync("   ", _memberRole, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.AssignUserRoleAsync("user\n1", _memberRole, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SetUserPermissionAsync("user-1", default, PermissionEffect.Allow, ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.SetUserPermissionAsync("user-1", _tasksRead, (PermissionEffect)99, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.UpsertRoleAsync(_memberRole, new string('x', 513), false, [], ct));
    }

    [Fact]
    public void Validator_RejectsInvalidPostgresConnectionStringWithoutEchoingPassword()
    {
        KernPermissionsOptions options = new()
        {
            PostgresConnectionString = "Host=;Password=super-secret-pg-pass",
        };

        KernStartupException ex = Assert.Throws<KernStartupException>(() => KernPermissionsValidator.Validate(options));
        Assert.NotEmpty(ex.Errors);
        Assert.DoesNotContain(ex.Errors, static e => e.Contains("super-secret-pg-pass", StringComparison.Ordinal));
    }

    private static async Task<StoreHarness> CreateStoreAsync(string driver, CancellationToken ct)
    {
        FakeTimeProvider timeProvider = new(_fixedNow);
        if (string.Equals(driver, _memoryDriver, StringComparison.Ordinal))
        {
            InMemoryPermissionStore memory = new(timeProvider);
            await memory.EnsureSchemaAsync(ct);
            return new StoreHarness(memory, timeProvider, database: null);
        }

        KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(GetAdminConnectionString(), cancellationToken: ct);
        PostgresPermissionStore postgres = new(database.ConnectionString, timeProvider, useClientClock: true);
        await postgres.EnsureSchemaAsync(ct);
        return new StoreHarness(postgres, timeProvider, database);
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }

    private sealed class StoreHarness(
        IPermissionStore store,
        FakeTimeProvider timeProvider,
        KernPostgresTestDatabase? database) : IAsyncDisposable
    {
        public IPermissionStore Store { get; } = store;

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
