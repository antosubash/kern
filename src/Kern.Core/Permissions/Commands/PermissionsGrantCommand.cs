using Spectre.Console;

namespace Kern.Core.Permissions.Commands;

/// <summary>
/// Grants a declared permission to a role or user (never echoing raw user identifiers, Rule 14).
/// </summary>
public sealed class PermissionsGrantCommand : IKernCommand
{
    private const string _usage = "permissions:grant (--role <role> | --user <userId>) <permission>";

    public string Name => "permissions:grant";

    public string Description => "Grant a declared permission to a role or user";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!PermissionCommandHelpers.TryParseGrantOrRevokeArgs(
                context.Arguments,
                allowDenyFlag: false,
                _usage,
                out string? roleName,
                out string? userId,
                out string? permissionName,
                out _,
                out string? parseError))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(parseError!)}[/]");
            return 1;
        }

        if (!PermissionCommandHelpers.TryResolveServices(context, Name, out IPermissionStore store, out IKernPermissionManager manager, out KernPermissionsOptions options))
        {
            return 1;
        }

        if (!options.TryParseDeclaredPermission(permissionName, out KernPermission permission))
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Permission '{permissionName}' is not declared.")}[/]");
            return 1;
        }

        await store.EnsureSchemaAsync(cancellationToken);

        if (roleName is not null)
        {
            if (!KernPermissionValidation.TryValidateRoleName(roleName, out string? roleError))
            {
                context.Console.MarkupLine($"[red]{Markup.Escape(roleError!)}[/]");
                return 1;
            }

            KernRole role = new(roleName);
            bool granted = await manager.GrantRolePermissionAsync(role, permission, cancellationToken);
            if (!granted)
            {
                context.Console.MarkupLine(
                    $"[red]{Markup.Escape($"Role '{role.Name}' does not exist.")}[/]");
                return 1;
            }

            context.Console.MarkupLine(
                $"[green]{Markup.Escape($"Granted permission '{permission.Name}' to role '{role.Name}'.")}[/]");
            return 0;
        }

        if (!KernPermissionValidation.TryValidateUserId(userId, out string? userError))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(userError!)}[/]");
            return 1;
        }

        await manager.AllowUserPermissionAsync(userId!, permission, cancellationToken);
        context.Console.MarkupLine(
            $"[green]{Markup.Escape($"Granted permission '{permission.Name}' to target user.")}[/]");
        return 0;
    }
}
