using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Core.Permissions.Commands;

internal static class PermissionCommandHelpers
{
    public static bool TryResolveServices(
        KernCommandContext context,
        string commandName,
        out IPermissionStore store,
        out IKernPermissionManager manager,
        out KernPermissionsOptions options)
    {
        IPermissionStore? resolvedStore = context.App.Services.GetService<IPermissionStore>();
        IKernPermissionManager? resolvedManager = context.App.Services.GetService<IKernPermissionManager>();
        KernPermissionsOptions? resolvedOptions = context.App.Services.GetService<KernPermissionsOptions>();

        if (resolvedStore is null || resolvedManager is null || resolvedOptions is null)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Command '{commandName}' requires Kern permissions to be registered.")}[/]");
            store = null!;
            manager = null!;
            options = null!;
            return false;
        }

        store = resolvedStore;
        manager = resolvedManager;
        options = resolvedOptions;
        return true;
    }

    public static bool TryParseGrantOrRevokeArgs(
        IReadOnlyList<string> args,
        bool allowDenyFlag,
        string usage,
        out string? roleName,
        out string? userId,
        out string? permissionName,
        out bool isDeny,
        out string? error)
    {
        roleName = null;
        userId = null;
        permissionName = null;
        isDeny = false;
        error = null;

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--role", StringComparison.Ordinal))
            {
                if (roleName is not null || i + 1 >= args.Count)
                {
                    error = $"Invalid '--role' option. Usage: {usage}";
                    return false;
                }

                roleName = args[++i];
                continue;
            }

            if (string.Equals(arg, "--user", StringComparison.Ordinal))
            {
                if (userId is not null || i + 1 >= args.Count)
                {
                    error = $"Invalid '--user' option. Usage: {usage}";
                    return false;
                }

                userId = args[++i];
                continue;
            }

            if (allowDenyFlag && string.Equals(arg, "--deny", StringComparison.Ordinal))
            {
                if (isDeny)
                {
                    error = $"Duplicate '--deny' option. Usage: {usage}";
                    return false;
                }

                isDeny = true;
                continue;
            }

            if (arg.Length > 0 && arg[0] == '-')
            {
                error = $"Unknown option '{arg}'. Usage: {usage}";
                return false;
            }

            if (permissionName is not null)
            {
                error = $"Unexpected argument '{arg}'. Usage: {usage}";
                return false;
            }

            permissionName = arg;
        }

        if (roleName is not null && userId is not null)
        {
            error = $"Specify either '--role' or '--user', not both. Usage: {usage}";
            return false;
        }

        if (roleName is null && userId is null)
        {
            error = $"Missing target ('--role <role>' or '--user <userId>'). Usage: {usage}";
            return false;
        }

        if (isDeny && userId is null)
        {
            error = $"'--deny' can only be used with '--user'. Usage: {usage}";
            return false;
        }

        if (string.IsNullOrWhiteSpace(permissionName))
        {
            error = $"Missing permission name. Usage: {usage}";
            return false;
        }

        return true;
    }
}
