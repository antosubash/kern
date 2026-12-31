namespace Kern.Core.Permissions;

/// <summary>
/// Thread-safe in-memory <see cref="IPermissionStore"/> fake for unit tests and zero-config local development.
/// </summary>
public sealed class InMemoryPermissionStore : IPermissionStore
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<KernRole, RoleEntry> _roles = [];
    private readonly Dictionary<string, HashSet<KernRole>> _userRoles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<KernPermission, UserPermissionGrant>> _userPermissions = new(StringComparer.Ordinal);

    public InMemoryPermissionStore(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string DriverName => "in-memory";

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<KernRoleDefinition> UpsertRoleAsync(
        KernRole role,
        string? description,
        bool isSystem,
        IReadOnlyCollection<KernPermission> permissions,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernPermissionValidation.ValidateRole(role, nameof(role));
        ArgumentNullException.ThrowIfNull(permissions);

        if (!KernPermissionValidation.TryValidateDescription(description, out string? descError))
        {
            throw new ArgumentException(descError, nameof(description));
        }

        HashSet<KernPermission> normalized = [];
        foreach (KernPermission permission in permissions)
        {
            KernPermissionValidation.ValidatePermission(permission, nameof(permissions));
            normalized.Add(permission);
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            RoleEntry entry = new(role, description, isSystem, normalized, now);
            _roles[role] = entry;
            return Task.FromResult(ToDefinition(entry));
        }
    }

    public Task<bool> DeleteRoleAsync(KernRole role, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernPermissionValidation.ValidateRole(role, nameof(role));

        lock (_gate)
        {
            if (!_roles.TryGetValue(role, out RoleEntry? existing))
            {
                return Task.FromResult(false);
            }

            if (existing.IsSystem)
            {
                throw new InvalidOperationException($"System role '{role.Name}' cannot be deleted.");
            }

            _roles.Remove(role);
            foreach (HashSet<KernRole> assigned in _userRoles.Values)
            {
                assigned.Remove(role);
            }

            return Task.FromResult(true);
        }
    }

    public Task<KernRoleDefinition?> GetRoleAsync(KernRole role, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernPermissionValidation.ValidateRole(role, nameof(role));

        lock (_gate)
        {
            return Task.FromResult(_roles.TryGetValue(role, out RoleEntry? entry) ? ToDefinition(entry) : null);
        }
    }

    public Task<IReadOnlyList<KernRoleDefinition>> ListRolesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            IReadOnlyList<KernRoleDefinition> list = [.. _roles.Values
                .OrderBy(static r => r.Role)
                .Select(ToDefinition)];
            return Task.FromResult(list);
        }
    }

    public Task<bool> GrantRolePermissionAsync(
        KernRole role,
        KernPermission permission,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernPermissionValidation.ValidateRole(role, nameof(role));
        KernPermissionValidation.ValidatePermission(permission, nameof(permission));

        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (!_roles.TryGetValue(role, out RoleEntry? entry))
            {
                return Task.FromResult(false);
            }

            if (entry.Permissions.Add(permission))
            {
                entry.UpdatedAt = now;
            }

            return Task.FromResult(true);
        }
    }

    public Task<bool> RevokeRolePermissionAsync(
        KernRole role,
        KernPermission permission,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernPermissionValidation.ValidateRole(role, nameof(role));
        KernPermissionValidation.ValidatePermission(permission, nameof(permission));

        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (!_roles.TryGetValue(role, out RoleEntry? entry))
            {
                return Task.FromResult(false);
            }

            if (entry.Permissions.Remove(permission))
            {
                entry.UpdatedAt = now;
                return Task.FromResult(true);
            }

            return Task.FromResult(false);
        }
    }

    public Task<bool> AssignUserRoleAsync(
        string userId,
        KernRole role,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernPermissionValidation.ValidateUserId(userId, nameof(userId));
        KernPermissionValidation.ValidateRole(role, nameof(role));

        lock (_gate)
        {
            if (!_roles.ContainsKey(role))
            {
                return Task.FromResult(false);
            }

            if (!_userRoles.TryGetValue(userId, out HashSet<KernRole>? assigned))
            {
                assigned = [];
                _userRoles[userId] = assigned;
            }

            assigned.Add(role);
            return Task.FromResult(true);
        }
    }

    public Task<bool> RemoveUserRoleAsync(
        string userId,
        KernRole role,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernPermissionValidation.ValidateUserId(userId, nameof(userId));
        KernPermissionValidation.ValidateRole(role, nameof(role));

        lock (_gate)
        {
            if (!_userRoles.TryGetValue(userId, out HashSet<KernRole>? assigned))
            {
                return Task.FromResult(false);
            }

            bool removed = assigned.Remove(role);
            if (assigned.Count == 0)
            {
                _userRoles.Remove(userId);
            }

            return Task.FromResult(removed);
        }
    }

    public Task<IReadOnlyList<KernRole>> GetUserRolesAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernPermissionValidation.ValidateUserId(userId, nameof(userId));

        lock (_gate)
        {
            if (!_userRoles.TryGetValue(userId, out HashSet<KernRole>? assigned))
            {
                return Task.FromResult<IReadOnlyList<KernRole>>([]);
            }

            IReadOnlyList<KernRole> result = [.. assigned.Order()];
            return Task.FromResult(result);
        }
    }

    public Task SetUserPermissionAsync(
        string userId,
        KernPermission permission,
        PermissionEffect effect,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernPermissionValidation.ValidateUserId(userId, nameof(userId));
        KernPermissionValidation.ValidatePermission(permission, nameof(permission));

        if (!Enum.IsDefined(effect))
        {
            throw new ArgumentOutOfRangeException(nameof(effect), effect, "Unknown permission effect.");
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (!_userPermissions.TryGetValue(userId, out Dictionary<KernPermission, UserPermissionGrant>? grants))
            {
                grants = [];
                _userPermissions[userId] = grants;
            }

            grants[permission] = new UserPermissionGrant(userId, permission, effect, now);
            return Task.CompletedTask;
        }
    }

    public Task<bool> RemoveUserPermissionAsync(
        string userId,
        KernPermission permission,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernPermissionValidation.ValidateUserId(userId, nameof(userId));
        KernPermissionValidation.ValidatePermission(permission, nameof(permission));

        lock (_gate)
        {
            if (!_userPermissions.TryGetValue(userId, out Dictionary<KernPermission, UserPermissionGrant>? grants))
            {
                return Task.FromResult(false);
            }

            bool removed = grants.Remove(permission);
            if (grants.Count == 0)
            {
                _userPermissions.Remove(userId);
            }

            return Task.FromResult(removed);
        }
    }

    public Task<IReadOnlyList<UserPermissionGrant>> GetUserDirectPermissionsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernPermissionValidation.ValidateUserId(userId, nameof(userId));

        lock (_gate)
        {
            if (!_userPermissions.TryGetValue(userId, out Dictionary<KernPermission, UserPermissionGrant>? grants))
            {
                return Task.FromResult<IReadOnlyList<UserPermissionGrant>>([]);
            }

            IReadOnlyList<UserPermissionGrant> result = [.. grants.Values.OrderBy(static g => g.Permission)];
            return Task.FromResult(result);
        }
    }

    public Task<IReadOnlyList<KernPermission>> GetUserEffectivePermissionsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernPermissionValidation.ValidateUserId(userId, nameof(userId));

        lock (_gate)
        {
            HashSet<KernPermission> allowed = [];

            if (_userRoles.TryGetValue(userId, out HashSet<KernRole>? assignedRoles))
            {
                foreach (KernRole role in assignedRoles)
                {
                    if (_roles.TryGetValue(role, out RoleEntry? entry))
                    {
                        allowed.UnionWith(entry.Permissions);
                    }
                }
            }

            if (_userPermissions.TryGetValue(userId, out Dictionary<KernPermission, UserPermissionGrant>? grants))
            {
                foreach (UserPermissionGrant grant in grants.Values)
                {
                    if (grant.Effect == PermissionEffect.Allow)
                    {
                        allowed.Add(grant.Permission);
                    }
                }

                foreach (UserPermissionGrant grant in grants.Values)
                {
                    if (grant.Effect == PermissionEffect.Deny)
                    {
                        allowed.Remove(grant.Permission);
                    }
                }
            }

            IReadOnlyList<KernPermission> result = [.. allowed.Order()];
            return Task.FromResult(result);
        }
    }

    private static KernRoleDefinition ToDefinition(RoleEntry entry) =>
        new(entry.Role, entry.Description, entry.IsSystem, [.. entry.Permissions.Order()], entry.UpdatedAt);

    private sealed class RoleEntry(
        KernRole role,
        string? description,
        bool isSystem,
        HashSet<KernPermission> permissions,
        DateTimeOffset updatedAt)
    {
        public KernRole Role { get; } = role;

        public string? Description { get; } = description;

        public bool IsSystem { get; } = isSystem;

        public HashSet<KernPermission> Permissions { get; } = permissions;

        public DateTimeOffset UpdatedAt { get; set; } = updatedAt;
    }
}
