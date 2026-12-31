using Spectre.Console;

namespace Kern.Core.Permissions.Commands;

/// <summary>
/// Lists all compile-time declared permissions.
/// </summary>
public sealed class PermissionsListCommand : IKernCommand
{
    public string Name => "permissions:list";

    public string Description => "List declared application permissions";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Arguments.Count > 0)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Unknown option or argument '{context.Arguments[0]}'. Usage: permissions:list.")}[/]");
            return 1;
        }

        if (!PermissionCommandHelpers.TryResolveServices(context, Name, out IPermissionStore store, out _, out KernPermissionsOptions options))
        {
            return 1;
        }

        await store.EnsureSchemaAsync(cancellationToken);

        if (options.DeclaredPermissions.Count == 0)
        {
            context.Console.MarkupLine(
                $"[grey]{Markup.Escape($"No permissions declared ({store.DriverName}).")}[/]");
            return 0;
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .Title(Markup.Escape($"Declared Permissions ({store.DriverName})"))
            .AddColumn(new TableColumn("Permission").NoWrap())
            .AddColumn("Description");

        foreach ((KernPermission permission, KernPermissionDescriptor descriptor) in options.DeclaredPermissions.OrderBy(static pair => pair.Key))
        {
            table.AddRow(
                Markup.Escape(permission.Name),
                Markup.Escape(descriptor.Description ?? string.Empty));
        }

        context.Console.Write(table);
        return 0;
    }
}
