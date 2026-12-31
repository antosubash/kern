namespace Kern.Core.Permissions;

/// <summary>
/// Manages roles, role permission grants, user role assignments, and direct per-user
/// allow/deny overrides with immediate multi-node cache invalidation.
/// </summary>
public interface IKernPermissionManager
{
    Task SyncDeclaredRolesAsync(CancellationToken cancellationToken = default);

    Task<KernRoleDefinition> UpsertRoleAsync(
        KernRole role,
        string? description,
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

    Task<bool> AssignRoleAsync(
        string userId,
        KernRole role,
        CancellationToken cancellationToken = default);

    Task<bool> RemoveRoleAsync(
        string userId,
        KernRole role,
        CancellationToken cancellationToken = default);

    Task AllowUserPermissionAsync(
        string userId,
        KernPermission permission,
        CancellationToken cancellationToken = default);

    Task DenyUserPermissionAsync(
        string userId,
        KernPermission permission,
        CancellationToken cancellationToken = default);

    Task<bool> ClearUserPermissionAsync(
        string userId,
        KernPermission permission,
        CancellationToken cancellationToken = default);

    Task<UserPermissionSet> GetUserPermissionsAsync(
        string userId,
        CancellationToken cancellationToken = default);
}
