namespace Kern.Core.Permissions;

/// <summary>
/// Shared constants for multi-node permissions.
/// </summary>
public static class KernPermissionsConstants
{
    public const string CacheTag = "kern:permissions";
    public const string UserCacheTagPrefix = "kern:permissions:u:";
    public const string UserCacheKeyPrefix = "kern:permissions:eff:v1:";
    public const string PolicyPrefix = "kern:perm:";
    public const string AnyPolicyPrefix = "kern:perm-any:";
    public const string AllPolicyPrefix = "kern:perm-all:";
    public const string ApiTokenIdClaimType = "kern:tid";
    public const string ApiTokenScopeClaimType = "kern:scope";
    public const string ApiTokenWildcardScope = "*";

    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxCacheTtl = TimeSpan.FromHours(1);
}

/// <summary>
/// Strongly-typed handle for a declared application permission.
/// Public authorization and management APIs accept <see cref="KernPermission"/> rather than raw strings.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Naming",
    "CA1711:Identifiers should not have incorrect suffix",
    Justification = "KernPermission is a strongly-typed application permission handle, not a legacy CAS IPermission.")]
public readonly record struct KernPermission : IComparable<KernPermission>
{
    public KernPermission(string name)
    {
        if (!KernPermissionValidation.TryValidatePermissionName(name, out string? error))
        {
            throw new ArgumentException(error, nameof(name));
        }

        Name = name;
    }

    public string Name { get; }

    public bool IsEmpty => string.IsNullOrEmpty(Name);

    public int CompareTo(KernPermission other) =>
        string.CompareOrdinal(Name ?? string.Empty, other.Name ?? string.Empty);

    public static bool operator <(KernPermission left, KernPermission right) => left.CompareTo(right) < 0;

    public static bool operator <=(KernPermission left, KernPermission right) => left.CompareTo(right) <= 0;

    public static bool operator >(KernPermission left, KernPermission right) => left.CompareTo(right) > 0;

    public static bool operator >=(KernPermission left, KernPermission right) => left.CompareTo(right) >= 0;

    public override string ToString() => Name ?? string.Empty;

    /// <summary>
    /// Defines a strongly-typed permission descriptor for manual registration when not using
    /// the <c>[KernPermissions]</c> source generator.
    /// </summary>
    public static KernPermissionDescriptor Define(string name, string? description = null) =>
        new(new KernPermission(name), description);
}

/// <summary>
/// Strongly-typed handle for an application role.
/// </summary>
public readonly record struct KernRole : IComparable<KernRole>
{
    public KernRole(string name)
    {
        if (!KernPermissionValidation.TryValidateRoleName(name, out string? error))
        {
            throw new ArgumentException(error, nameof(name));
        }

        Name = name;
    }

    public string Name { get; }

    public bool IsEmpty => string.IsNullOrEmpty(Name);

    public int CompareTo(KernRole other) =>
        string.CompareOrdinal(Name ?? string.Empty, other.Name ?? string.Empty);

    public static bool operator <(KernRole left, KernRole right) => left.CompareTo(right) < 0;

    public static bool operator <=(KernRole left, KernRole right) => left.CompareTo(right) <= 0;

    public static bool operator >(KernRole left, KernRole right) => left.CompareTo(right) > 0;

    public static bool operator >=(KernRole left, KernRole right) => left.CompareTo(right) >= 0;

    public override string ToString() => Name ?? string.Empty;
}

/// <summary>
/// Metadata describing a declared permission registered at startup.
/// </summary>
public sealed record KernPermissionDescriptor(KernPermission Permission, string? Description = null);

/// <summary>
/// Effect of a direct per-user permission assignment. Explicit <see cref="Deny"/> always overrides
/// role grants and direct <see cref="Allow"/> grants.
/// </summary>
public enum PermissionEffect
{
    Allow = 0,
    Deny = 1,
}

/// <summary>
/// Persisted role definition and its granted permissions.
/// </summary>
public sealed record KernRoleDefinition(
    KernRole Role,
    string? Description,
    bool IsSystem,
    IReadOnlyList<KernPermission> Permissions,
    DateTimeOffset UpdatedAt);

/// <summary>
/// Persisted direct permission grant or denial assigned to a user.
/// </summary>
public sealed record UserPermissionGrant(
    string UserId,
    KernPermission Permission,
    PermissionEffect Effect,
    DateTimeOffset UpdatedAt);

/// <summary>
/// Complete permission state for a single user, including assigned roles, direct overrides,
/// and resolved effective permissions.
/// </summary>
public sealed record UserPermissionSet(
    string UserId,
    IReadOnlyList<KernRole> Roles,
    IReadOnlyList<UserPermissionGrant> DirectGrants,
    IReadOnlySet<KernPermission> EffectivePermissions);

/// <summary>
/// Startup-declared role definition synced to the backing store.
/// </summary>
public sealed record DeclaredKernRole(
    KernRole Role,
    string? Description,
    bool GrantAllDeclared,
    IReadOnlyList<KernPermission> GrantedPermissions);
