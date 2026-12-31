using System.Diagnostics;
using System.Security.Claims;
using Kern.Core.Diagnostics;
using Microsoft.Extensions.Caching.Hybrid;

namespace Kern.Core.Permissions;

/// <summary>
/// Multi-node permission evaluator and manager backed by <see cref="IPermissionStore"/> and
/// read-through <see cref="HybridCache"/> caching with strict Rule 11 and Rule 14 enforcement.
/// </summary>
public sealed class KernPermissionService : IKernPermissionEvaluator, IKernPermissionManager
{
    private static readonly IReadOnlySet<KernPermission> _emptySet = new HashSet<KernPermission>();

    private readonly IPermissionStore _store;
    private readonly KernPermissionsOptions _options;
    private readonly HybridCache? _cache;

    public KernPermissionService(
        IPermissionStore store,
        KernPermissionsOptions options,
        HybridCache? cache = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);

        _store = store;
        _options = options;
        _cache = cache;
    }

    public async ValueTask<bool> HasAsync(
        ClaimsPrincipal user,
        KernPermission permission,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        KernPermissionValidation.ValidatePermission(permission, nameof(permission));

        bool isDeclared = _options.IsDeclared(permission);
        string telemetryName = isDeclared ? permission.Name : "undeclared";

        using Activity? activity = KernDiagnostics.PermissionsSource.StartActivity("permissions.evaluate");
        activity?.SetTag("kern.permission.name", telemetryName);

        if (!isDeclared)
        {
            RecordEvaluation(activity, telemetryName, allowed: false);
            return false;
        }

        IReadOnlySet<KernPermission> effective = await GetEffectiveAsync(user, cancellationToken);
        bool allowed = effective.Contains(permission);
        RecordEvaluation(activity, telemetryName, allowed);
        return allowed;
    }

    public async ValueTask<bool> HasAnyAsync(
        ClaimsPrincipal user,
        ReadOnlyMemory<KernPermission> permissions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (permissions.IsEmpty)
        {
            return false;
        }

        IReadOnlySet<KernPermission> effective = await GetEffectiveAsync(user, cancellationToken);
        ReadOnlySpan<KernPermission> span = permissions.Span;
        bool allowed = false;

        for (int i = 0; i < span.Length; i++)
        {
            KernPermission permission = span[i];
            KernPermissionValidation.ValidatePermission(permission, nameof(permissions));
            if (_options.IsDeclared(permission) && effective.Contains(permission))
            {
                allowed = true;
                break;
            }
        }

        using Activity? activity = KernDiagnostics.PermissionsSource.StartActivity("permissions.evaluate_any");
        activity?.SetTag("kern.permission.name", "any");
        RecordEvaluation(activity, "any", allowed);
        return allowed;
    }

    public async ValueTask<bool> HasAllAsync(
        ClaimsPrincipal user,
        ReadOnlyMemory<KernPermission> permissions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (permissions.IsEmpty)
        {
            return false;
        }

        IReadOnlySet<KernPermission> effective = await GetEffectiveAsync(user, cancellationToken);
        ReadOnlySpan<KernPermission> span = permissions.Span;
        bool allowed = true;

        for (int i = 0; i < span.Length; i++)
        {
            KernPermission permission = span[i];
            KernPermissionValidation.ValidatePermission(permission, nameof(permissions));
            if (!_options.IsDeclared(permission) || !effective.Contains(permission))
            {
                allowed = false;
                break;
            }
        }

        using Activity? activity = KernDiagnostics.PermissionsSource.StartActivity("permissions.evaluate_all");
        activity?.SetTag("kern.permission.name", "all");
        RecordEvaluation(activity, "all", allowed);
        return allowed;
    }

    public async ValueTask<IReadOnlySet<KernPermission>> GetEffectiveAsync(
        ClaimsPrincipal user,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);

        if (user.Identity?.IsAuthenticated != true)
        {
            return _emptySet;
        }

        string? userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!KernPermissionValidation.TryValidateUserId(userId, out _))
        {
            return _emptySet;
        }

        IReadOnlySet<KernPermission> effective = await GetEffectiveForUserAsync(userId!, cancellationToken);
        if (effective.Count == 0)
        {
            return _emptySet;
        }

        // Enforce least-privilege scope intersection for Kern.Auth personal access tokens.
        if (user.HasClaim(static c => string.Equals(c.Type, KernPermissionsConstants.ApiTokenIdClaimType, StringComparison.Ordinal)))
        {
            return IntersectWithApiTokenScopes(user, effective);
        }

        return effective;
    }

    public async ValueTask<IReadOnlySet<KernPermission>> GetEffectiveForUserAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateUserId(userId, nameof(userId));

        string[] names = await GetCachedEffectiveNamesAsync(userId, cancellationToken);
        if (names.Length == 0)
        {
            return _emptySet;
        }

        HashSet<KernPermission> set = new(names.Length);
        for (int i = 0; i < names.Length; i++)
        {
            if (_options.TryParseDeclaredPermission(names[i], out KernPermission declared))
            {
                set.Add(declared);
            }
        }

        return set;
    }

    public async Task SyncDeclaredRolesAsync(CancellationToken cancellationToken = default)
    {
        await _store.EnsureSchemaAsync(cancellationToken);

        foreach ((KernRole role, DeclaredKernRole declared) in _options.DeclaredRoles)
        {
            IReadOnlyList<KernPermission> resolved = _options.ResolveRolePermissions(declared);
            _ = await _store.UpsertRoleAsync(
                role,
                declared.Description,
                isSystem: true,
                resolved,
                cancellationToken);
        }

        await InvalidateAllCacheAsync(cancellationToken);
    }

    public async Task<KernRoleDefinition> UpsertRoleAsync(
        KernRole role,
        string? description,
        IReadOnlyCollection<KernPermission> permissions,
        CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateRole(role, nameof(role));
        ArgumentNullException.ThrowIfNull(permissions);
        EnsureAllDeclared(permissions, nameof(permissions));

        bool isSystem = _options.IsDeclaredRole(role);
        KernRoleDefinition definition = await _store.UpsertRoleAsync(
            role,
            description,
            isSystem,
            permissions,
            cancellationToken);

        await InvalidateAllCacheAsync(cancellationToken);
        return definition;
    }

    public async Task<bool> DeleteRoleAsync(KernRole role, CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateRole(role, nameof(role));

        bool deleted = await _store.DeleteRoleAsync(role, cancellationToken);
        if (deleted)
        {
            await InvalidateAllCacheAsync(cancellationToken);
        }

        return deleted;
    }

    public Task<KernRoleDefinition?> GetRoleAsync(KernRole role, CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateRole(role, nameof(role));
        return _store.GetRoleAsync(role, cancellationToken);
    }

    public Task<IReadOnlyList<KernRoleDefinition>> ListRolesAsync(CancellationToken cancellationToken = default) =>
        _store.ListRolesAsync(cancellationToken);

    public async Task<bool> GrantRolePermissionAsync(
        KernRole role,
        KernPermission permission,
        CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateRole(role, nameof(role));
        EnsureDeclared(permission, nameof(permission));

        bool updated = await _store.GrantRolePermissionAsync(role, permission, cancellationToken);
        if (updated)
        {
            await InvalidateAllCacheAsync(cancellationToken);
        }

        return updated;
    }

    public async Task<bool> RevokeRolePermissionAsync(
        KernRole role,
        KernPermission permission,
        CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateRole(role, nameof(role));
        EnsureDeclared(permission, nameof(permission));

        bool updated = await _store.RevokeRolePermissionAsync(role, permission, cancellationToken);
        if (updated)
        {
            await InvalidateAllCacheAsync(cancellationToken);
        }

        return updated;
    }

    public async Task<bool> AssignRoleAsync(
        string userId,
        KernRole role,
        CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateUserId(userId, nameof(userId));
        KernPermissionValidation.ValidateRole(role, nameof(role));

        bool assigned = await _store.AssignUserRoleAsync(userId, role, cancellationToken);
        if (assigned)
        {
            await InvalidateUserCacheAsync(userId, cancellationToken);
        }

        return assigned;
    }

    public async Task<bool> RemoveRoleAsync(
        string userId,
        KernRole role,
        CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateUserId(userId, nameof(userId));
        KernPermissionValidation.ValidateRole(role, nameof(role));

        bool removed = await _store.RemoveUserRoleAsync(userId, role, cancellationToken);
        if (removed)
        {
            await InvalidateUserCacheAsync(userId, cancellationToken);
        }

        return removed;
    }

    public async Task AllowUserPermissionAsync(
        string userId,
        KernPermission permission,
        CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateUserId(userId, nameof(userId));
        EnsureDeclared(permission, nameof(permission));

        await _store.SetUserPermissionAsync(userId, permission, PermissionEffect.Allow, cancellationToken);
        await InvalidateUserCacheAsync(userId, cancellationToken);
    }

    public async Task DenyUserPermissionAsync(
        string userId,
        KernPermission permission,
        CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateUserId(userId, nameof(userId));
        EnsureDeclared(permission, nameof(permission));

        await _store.SetUserPermissionAsync(userId, permission, PermissionEffect.Deny, cancellationToken);
        await InvalidateUserCacheAsync(userId, cancellationToken);
    }

    public async Task<bool> ClearUserPermissionAsync(
        string userId,
        KernPermission permission,
        CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateUserId(userId, nameof(userId));
        EnsureDeclared(permission, nameof(permission));

        bool removed = await _store.RemoveUserPermissionAsync(userId, permission, cancellationToken);
        if (removed)
        {
            await InvalidateUserCacheAsync(userId, cancellationToken);
        }

        return removed;
    }

    public async Task<UserPermissionSet> GetUserPermissionsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        KernPermissionValidation.ValidateUserId(userId, nameof(userId));

        IReadOnlyList<KernRole> roles = await _store.GetUserRolesAsync(userId, cancellationToken);
        IReadOnlyList<UserPermissionGrant> direct = await _store.GetUserDirectPermissionsAsync(userId, cancellationToken);
        IReadOnlySet<KernPermission> effective = await GetEffectiveForUserAsync(userId, cancellationToken);

        return new UserPermissionSet(userId, roles, direct, effective);
    }

    private async ValueTask<string[]> GetCachedEffectiveNamesAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        if (_cache is null)
        {
            return await LoadEffectiveNamesAsync(userId, cancellationToken);
        }

        string userHash = KernPermissionValidation.HashUserId(userId);
        string cacheKey = KernPermissionsConstants.UserCacheKeyPrefix + userHash;
        string userTag = KernPermissionsConstants.UserCacheTagPrefix + userHash;

        HybridCacheEntryOptions entryOptions = new()
        {
            Expiration = _options.CacheTtl,
            LocalCacheExpiration = _options.CacheTtl,
        };

        return await _cache.GetOrCreateAsync(
            cacheKey,
            state: (Service: this, UserId: userId),
            factory: static async (state, ct) => await state.Service.LoadEffectiveNamesAsync(state.UserId, ct),
            options: entryOptions,
            tags: [KernPermissionsConstants.CacheTag, userTag],
            cancellationToken: cancellationToken);
    }

    private async Task<string[]> LoadEffectiveNamesAsync(string userId, CancellationToken cancellationToken)
    {
        IReadOnlyList<KernPermission> effective = await _store.GetUserEffectivePermissionsAsync(userId, cancellationToken);
        if (effective.Count == 0)
        {
            return [];
        }

        string[] names = new string[effective.Count];
        for (int i = 0; i < effective.Count; i++)
        {
            names[i] = effective[i].Name;
        }

        return names;
    }

    private ValueTask InvalidateUserCacheAsync(string userId, CancellationToken cancellationToken)
    {
        if (_cache is null)
        {
            return ValueTask.CompletedTask;
        }

        string userTag = KernPermissionsConstants.UserCacheTagPrefix + KernPermissionValidation.HashUserId(userId);
        return _cache.RemoveByTagAsync(userTag, cancellationToken);
    }

    private ValueTask InvalidateAllCacheAsync(CancellationToken cancellationToken) =>
        _cache is null
            ? ValueTask.CompletedTask
            : _cache.RemoveByTagAsync(KernPermissionsConstants.CacheTag, cancellationToken);

    private void EnsureDeclared(KernPermission permission, string paramName)
    {
        KernPermissionValidation.ValidatePermission(permission, paramName);
        if (!_options.IsDeclared(permission))
        {
            throw new ArgumentException(
                $"Permission '{permission.Name}' is not declared in KernPermissionsOptions.",
                paramName);
        }
    }

    private void EnsureAllDeclared(IReadOnlyCollection<KernPermission> permissions, string paramName)
    {
        foreach (KernPermission permission in permissions)
        {
            EnsureDeclared(permission, paramName);
        }
    }

    private static IReadOnlySet<KernPermission> IntersectWithApiTokenScopes(
        ClaimsPrincipal user,
        IReadOnlySet<KernPermission> effective)
    {
        HashSet<string> scopes = new(StringComparer.Ordinal);
        foreach (Claim claim in user.FindAll(KernPermissionsConstants.ApiTokenScopeClaimType))
        {
            if (string.Equals(claim.Value, KernPermissionsConstants.ApiTokenWildcardScope, StringComparison.Ordinal))
            {
                return effective;
            }

            if (!string.IsNullOrWhiteSpace(claim.Value))
            {
                scopes.Add(claim.Value);
            }
        }

        if (scopes.Count == 0)
        {
            return _emptySet;
        }

        HashSet<KernPermission> intersected = [];
        foreach (KernPermission permission in effective)
        {
            if (scopes.Contains(permission.Name))
            {
                intersected.Add(permission);
            }
        }

        return intersected;
    }

    private static void RecordEvaluation(Activity? activity, string permissionName, bool allowed)
    {
        string outcome = allowed ? "allowed" : "denied";
        activity?.SetTag("kern.permission.outcome", outcome);
        KernDiagnostics.PermissionEvaluations.Add(
            1,
            new KeyValuePair<string, object?>("kern.permission.name", permissionName),
            new KeyValuePair<string, object?>("kern.permission.outcome", outcome));
    }
}
