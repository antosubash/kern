using System.Security.Claims;

namespace Kern.Core.Permissions;

/// <summary>
/// Evaluates strongly-typed permissions for authenticated principals and users across nodes.
/// </summary>
public interface IKernPermissionEvaluator
{
    ValueTask<bool> HasAsync(
        ClaimsPrincipal user,
        KernPermission permission,
        CancellationToken cancellationToken = default);

    ValueTask<bool> HasAnyAsync(
        ClaimsPrincipal user,
        ReadOnlyMemory<KernPermission> permissions,
        CancellationToken cancellationToken = default);

    ValueTask<bool> HasAllAsync(
        ClaimsPrincipal user,
        ReadOnlyMemory<KernPermission> permissions,
        CancellationToken cancellationToken = default);

    ValueTask<IReadOnlySet<KernPermission>> GetEffectiveAsync(
        ClaimsPrincipal user,
        CancellationToken cancellationToken = default);

    ValueTask<IReadOnlySet<KernPermission>> GetEffectiveForUserAsync(
        string userId,
        CancellationToken cancellationToken = default);
}
