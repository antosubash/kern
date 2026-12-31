using System.Security.Claims;
using Kern.Core.Permissions;
using Kern.Playground.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kern.Playground.Routes;

public static class PermissionRoutes
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        routes.MapGet(
            "/permissions/me",
            static async (
                ClaimsPrincipal user,
                IKernPermissionEvaluator evaluator,
                CancellationToken cancellationToken) =>
            {
                IReadOnlySet<KernPermission> effective = await evaluator.GetEffectiveAsync(user, cancellationToken);
                string[] sorted = [.. effective.Select(static p => p.Name).Order(StringComparer.Ordinal)];
                return TypedResults.Ok(new { permissions = sorted });
            })
            .RequireAuthorization()
            .WithName("api.permissions.me");

        routes.MapGet(
            "/admin/permissions",
            static async (
                KernPermissionsOptions options,
                IKernPermissionManager manager,
                CancellationToken cancellationToken) =>
            {
                IReadOnlyList<KernRoleDefinition> roles = await manager.ListRolesAsync(cancellationToken);
                return TypedResults.Ok(new
                {
                    declared = options.DeclaredPermissions.Values
                        .OrderBy(static d => d.Permission)
                        .Select(static d => new { name = d.Permission.Name, description = d.Description })
                        .ToArray(),
                    roles = roles
                        .Select(static r => new
                        {
                            name = r.Role.Name,
                            description = r.Description,
                            isSystem = r.IsSystem,
                            permissions = r.Permissions.Select(static p => p.Name).ToArray(),
                        })
                        .ToArray(),
                });
            })
            .RequirePermission(AppPermissions.PermissionsManage)
            .WithName("api.admin.permissions");
    }
}
