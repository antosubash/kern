using Spectre.Console;

namespace Kern.Core.Permissions.Commands;

/// <summary>
/// Revokes a declared permission from a role, clears a user's direct override, or records an explicit
/// user denial (<c>--deny</c>) without echoing raw user identifiers (Rule 14).
/// </summary>
public sealed class PermissionsRevokeCommand : IKernCommand
{
    private const string _usage = "permissions:revoke (--role <role> | --user <userId> [--deny]) <permission>";

    public string Name => "permissions:revoke";

    public string Description => "Revoke or explicitly deny a declared permission for a role or user";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!PermissionCommandHelpers.TryParseGrantOrRevokeArgs(
                context.Arguments,
                allowDenyFlag: true,
                _usage,
                out string? roleName,
                out string? userId,
                out string? permissionName,
                out bool isDeny,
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
            bool revoked = await manager.RevokeRolePermissionAsync(role, permission, cancellationToken);
            if (!revoked)
            {
                context.Console.MarkupLine(
                    $"[yellow]{Markup.Escape($"Permission '{permission.Name}' was not granted to role '{role.Name}'.")}[/]");
                return 0;
            }

            context.Console.MarkupLine(
                $"[green]{Markup.Escape($"Revoked permission '{permission.Name}' from role '{role.Name}'.")}[/]");
            return 0;
        }

        if (!KernPermissionValidation.TryValidateUserId(userId, out string? userError))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(userError!)}[/]");
            return 1;
        }

        if (isDeny)
        {
            await manager.DenyUserPermissionAsync(userId!, permission, cancellationToken);
            context.Console.MarkupLine(
                $"[green]{Markup.Escape($"Recorded explicit denial for permission '{permission.Name}' on target user.")}[/]");
            return 0;
        }

        bool cleared = await manager.ClearUserPermissionAsync(userId!, permission, cancellationToken);
        string message = cleared
            ? $"Cleared direct permission override '{permission.Name}' for target user."
            : $"No direct permission override '{permission.Name}' was present for target user.";
        context.Console.MarkupLine($"[green]{Markup.Escape(message)}[/]");
        return 0;
    }
}
