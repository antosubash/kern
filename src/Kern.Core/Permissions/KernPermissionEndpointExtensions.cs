using Microsoft.AspNetCore.Builder;

namespace Kern.Core.Permissions;

/// <summary>
/// Endpoint metadata recording strongly-typed permissions checked by <see cref="KernPermissionsStartupValidator"/>.
/// </summary>
public sealed record PermissionRequirementMetadata(
    PermissionMatchMode Mode,
    IReadOnlyList<KernPermission> Permissions);

/// <summary>
/// Minimal API endpoint extensions for strongly-typed permission authorization.
/// </summary>
public static class KernPermissionEndpointExtensions
{
    /// <summary>
    /// Requires the authenticated principal to hold the specified declared <see cref="KernPermission"/>.
    /// Fails startup validation if the permission is not declared in <see cref="KernPermissionsOptions"/>.
    /// </summary>
    public static TBuilder RequirePermission<TBuilder>(this TBuilder builder, KernPermission permission)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        KernPermissionValidation.ValidatePermission(permission, nameof(permission));

        string policyName = KernPermissionPolicyName.For(permission);
        builder.WithMetadata(new PermissionRequirementMetadata(PermissionMatchMode.All, [permission]));
        builder.RequireAuthorization(policyName);
        return builder;
    }

    /// <summary>
    /// Requires the authenticated principal to hold at least one of the specified declared permissions.
    /// </summary>
    public static TBuilder RequireAnyPermission<TBuilder>(
        this TBuilder builder,
        params ReadOnlySpan<KernPermission> permissions)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);

        string policyName = KernPermissionPolicyName.ForAny(permissions);
        KernPermission[] copy = permissions.ToArray();
        builder.WithMetadata(new PermissionRequirementMetadata(PermissionMatchMode.Any, copy));
        builder.RequireAuthorization(policyName);
        return builder;
    }

    /// <summary>
    /// Requires the authenticated principal to hold every one of the specified declared permissions.
    /// </summary>
    public static TBuilder RequireAllPermissions<TBuilder>(
        this TBuilder builder,
        params ReadOnlySpan<KernPermission> permissions)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);

        string policyName = KernPermissionPolicyName.ForAll(permissions);
        KernPermission[] copy = permissions.ToArray();
        builder.WithMetadata(new PermissionRequirementMetadata(PermissionMatchMode.All, copy));
        builder.RequireAuthorization(policyName);
        return builder;
    }
}
