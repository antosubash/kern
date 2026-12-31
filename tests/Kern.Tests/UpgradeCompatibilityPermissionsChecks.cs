using Kern.Core.Permissions;
using Kern.Data.Permissions;

namespace Kern.Tests;

internal static class UpgradeCompatibilityPermissionsChecks
{
    private static readonly KernRole _role = new("UpgradeRole");
    private static readonly KernPermission _readPerm = new("upgrade.read");
    private static readonly KernPermission _writePerm = new("upgrade.write");
    private const string _userId = "user-upgrade-probe";

    public static async Task SeedAsync(
        string connectionString,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        await using PostgresPermissionStore store = new(connectionString, timeProvider, useClientClock: true);
        await store.EnsureSchemaAsync(cancellationToken);
        await store.UpsertRoleAsync(_role, "Upgrade test role", isSystem: false, [_readPerm, _writePerm], cancellationToken);
        Assert.True(await store.AssignUserRoleAsync(_userId, _role, cancellationToken));
        await store.SetUserPermissionAsync(_userId, _writePerm, PermissionEffect.Deny, cancellationToken);
    }

    public static async Task VerifyAsync(
        string connectionString,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        await using PostgresPermissionStore store = new(connectionString, timeProvider, useClientClock: true);
        await store.EnsureSchemaAsync(cancellationToken);

        KernRoleDefinition? role = await store.GetRoleAsync(_role, cancellationToken);
        Assert.NotNull(role);
        Assert.Equal([_readPerm, _writePerm], role.Permissions);

        IReadOnlyList<KernPermission> effective = await store.GetUserEffectivePermissionsAsync(_userId, cancellationToken);
        Assert.Equal([_readPerm], effective);
    }
}
