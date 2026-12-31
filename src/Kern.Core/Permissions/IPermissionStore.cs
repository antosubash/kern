namespace Kern.Core.Permissions;

/// <summary>
/// Pluggable multi-node backing store for roles, role permissions, user-role assignments,
/// and direct per-user permission overrides.
/// </summary>
public interface IPermissionStore
{
    string DriverName { get; }

    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    Task<KernRoleDefinition> UpsertRoleAsync(
        KernRole role,
        string? description,
        bool isSystem,
        IReadOnlyCollection<KernPermission> permissions,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteRoleAsync(KernRole role, CancellationToken cancellationToken = default);

    Task<KernRoleDefinition?> GetRoleAsync(KernRole role, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<KernRoleDefinition>> ListRolesAsync(CancellationToken cancellationToken = default);

    Task<bool> GrantRolePermissionAsync(
        KernRole role,
        KernPermission permission,
        CancellationToken cancellationToken = default);

    Task<bool> RevokeRolePermissionAsync(
        KernRole role,
        KernPermission permission,
        CancellationToken cancellationToken = default);

    Task<bool> AssignUserRoleAsync(
        string userId,
        KernRole role,
        CancellationToken cancellationToken = default);

    Task<bool> RemoveUserRoleAsync(
        string userId,
        KernRole role,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<KernRole>> GetUserRolesAsync(
        string userId,
        CancellationToken cancellationToken = default);

    Task SetUserPermissionAsync(
        string userId,
        KernPermission permission,
        PermissionEffect effect,
        CancellationToken cancellationToken = default);

    Task<bool> RemoveUserPermissionAsync(
        string userId,
        KernPermission permission,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UserPermissionGrant>> GetUserDirectPermissionsAsync(
        string userId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<KernPermission>> GetUserEffectivePermissionsAsync(
        string userId,
        CancellationToken cancellationToken = default);
}
