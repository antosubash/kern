using System.Globalization;
using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Data.Seeding;

/// <summary>
/// Built-in <c>db:seed</c> CLI command running registered <see cref="IKernSeeder"/> implementations
/// with strict flag parsing and fail-closed Production protection (Rule 11).
/// </summary>
public sealed class DbSeedCommand : IKernCommand
{
    public string Name => "db:seed";

    public string Description => "Run registered idempotent database seeders";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(context.Arguments, out string? seederName, out bool allowProduction, out bool dryRun, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        IKernSeederRunner? runner = context.App.Services.GetService<IKernSeederRunner>();
        if (runner is null)
        {
            Panel warning = new Panel("[yellow]Database seeders are not registered in this application.[/]")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Yellow)
                .Header("db:seed");

            context.Console.Write(warning);
            return 1;
        }

        KernSeederResult result;
        try
        {
            result = await runner.RunAsync(seederName, allowProduction, dryRun, cancellationToken);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KernStartupException)
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
            return 1;
        }

        if (result.Executions.Count == 0)
        {
            context.Console.MarkupLine("[grey]No seeders registered.[/]");
            return 0;
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .Title(result.DryRun ? "Database Seeders (Dry Run)" : "Database Seeders")
            .AddColumn("Order")
            .AddColumn("Seeder")
            .AddColumn("Prod Allowed")
            .AddColumn("Status")
            .AddColumn("Duration");

        foreach (KernSeederExecution exec in result.Executions)
        {
            string status = exec.Executed ? "[green]Seeded[/]" : "[yellow]Planned[/]";
            string duration = exec.Executed
                ? string.Create(CultureInfo.InvariantCulture, $"{exec.Duration.TotalMilliseconds:F1} ms")
                : "-";

            table.AddRow(
                Markup.Escape(exec.Order.ToString(CultureInfo.InvariantCulture)),
                Markup.Escape(exec.Name),
                exec.AllowInProduction ? "yes" : "no",
                status,
                Markup.Escape(duration));
        }

        context.Console.Write(table);
        return 0;
    }

    private static bool TryParseArguments(
        IReadOnlyList<string> args,
        out string? seederName,
        out bool allowProduction,
        out bool dryRun,
        out string? error)
    {
        seederName = null;
        allowProduction = false;
        dryRun = false;
        error = null;
        bool seederSpecified = false;

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--allow-production", StringComparison.Ordinal))
            {
                if (allowProduction)
                {
                    error = "Option '--allow-production' may only be specified once.";
                    return false;
                }

                allowProduction = true;
            }
            else if (string.Equals(arg, "--dry-run", StringComparison.Ordinal))
            {
                if (dryRun)
                {
                    error = "Option '--dry-run' may only be specified once.";
                    return false;
                }

                dryRun = true;
            }
            else if (string.Equals(arg, "--seeder", StringComparison.Ordinal) ||
                     arg.StartsWith("--seeder=", StringComparison.Ordinal))
            {
                if (seederSpecified)
                {
                    error = "Option '--seeder' may only be specified once.";
                    return false;
                }

                string raw;
                if (string.Equals(arg, "--seeder", StringComparison.Ordinal))
                {
                    if (i + 1 >= args.Count)
                    {
                        error = "Missing value for '--seeder'. Usage: db:seed [--seeder <name>] [--allow-production] [--dry-run].";
                        return false;
                    }

                    i++;
                    raw = args[i];
                }
                else
                {
                    raw = arg["--seeder=".Length..];
                }

                if (!KernSeederRunner.IsValidSeederName(raw))
                {
                    error = $"Invalid seeder name '{raw}'. Use lowercase ASCII letters, digits, '.', '_', or '-'.";
                    return false;
                }

                seederName = raw;
                seederSpecified = true;
            }
            else
            {
                error = $"Unknown option or argument '{arg}'. Usage: db:seed [--seeder <name>] [--allow-production] [--dry-run].";
                return false;
            }
        }

        return true;
    }
}
