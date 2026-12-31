using System.Globalization;
using Spectre.Console;

namespace Kern.Core.Permissions.Commands;

/// <summary>
/// Lists roles and their granted permissions from the backing store.
/// </summary>
public sealed class PermissionsRolesCommand : IKernCommand
{
    public string Name => "permissions:roles";

    public string Description => "List persisted roles and their granted permissions";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Arguments.Count > 0)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Unknown option or argument '{context.Arguments[0]}'. Usage: permissions:roles.")}[/]");
            return 1;
        }

        if (!PermissionCommandHelpers.TryResolveServices(context, Name, out IPermissionStore store, out _, out _))
        {
            return 1;
        }

        await store.EnsureSchemaAsync(cancellationToken);
        IReadOnlyList<KernRoleDefinition> roles = await store.ListRolesAsync(cancellationToken);

        if (roles.Count == 0)
        {
            context.Console.MarkupLine(
                $"[grey]{Markup.Escape($"No roles found ({store.DriverName}).")}[/]");
            return 0;
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .Title(Markup.Escape($"Roles ({store.DriverName})"))
            .AddColumn(new TableColumn("Role").NoWrap())
            .AddColumn(new TableColumn("Kind").NoWrap())
            .AddColumn(new TableColumn("Permissions").NoWrap())
            .AddColumn("Updated (UTC)")
            .AddColumn("Description");

        foreach (KernRoleDefinition role in roles)
        {
            string kind = role.IsSystem ? "[blue]system[/]" : "[grey]custom[/]";
            string permsDisplay = role.Permissions.Count > 0
                ? Markup.Escape(string.Join(", ", role.Permissions.Select(static p => p.Name)))
                : "-";
            string updated = Markup.Escape(role.UpdatedAt.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture));

            table.AddRow(
                Markup.Escape(role.Role.Name),
                kind,
                permsDisplay,
                updated,
                Markup.Escape(role.Description ?? string.Empty));
        }

        context.Console.Write(table);
        return 0;
    }
}
