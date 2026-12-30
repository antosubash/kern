using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Core.Locks.Commands;

/// <summary>
/// Force-releases an active distributed lock while preserving its monotonic fencing counter.
/// Requires an explicit <c>--force</c> flag (Rule 11) and never echoes raw lock names (Rule 14).
/// </summary>
public sealed class LockReleaseCommand : IKernCommand
{
    public string Name => "lock:release";

    public string Description => "Force-release an active distributed lock";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(context.Arguments, out string? lockName, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        ILockStore? store = context.App.Services.GetService<ILockStore>();
        if (store is null)
        {
            Panel warning = new Panel("[yellow]Kern locks are not registered in this application.[/]")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Yellow)
                .Header("lock:release");

            context.Console.Write(warning);
            return 1;
        }

        await store.EnsureSchemaAsync(cancellationToken);
        bool released = await store.ForceReleaseAsync(lockName!, cancellationToken);
        string hashPrefix = KernLockValidation.ComputeTelemetryHash(lockName!);

        // Never echo raw lock names in confirmation or error output (Rule 14).
        if (!released)
        {
            context.Console.MarkupLine(
                $"[yellow]{Markup.Escape($"No active distributed lock found for hash '{hashPrefix}'.")}[/]");
            return 1;
        }

        context.Console.MarkupLine(
            $"[green]{Markup.Escape($"Force-released distributed lock '{hashPrefix}'.")}[/]");
        return 0;
    }

    private static bool TryParseArguments(IReadOnlyList<string> args, out string? lockName, out string? error)
    {
        lockName = null;
        error = null;
        bool forceSpecified = false;

        foreach (string arg in args)
        {
            if (string.Equals(arg, "--force", StringComparison.Ordinal))
            {
                if (forceSpecified)
                {
                    error = "Option '--force' may only be specified once.";
                    return false;
                }

                forceSpecified = true;
                continue;
            }

            if (arg.StartsWith('-', StringComparison.Ordinal))
            {
                error = $"Unknown option '{arg}'. Usage: lock:release <name> --force.";
                return false;
            }

            if (lockName is not null)
            {
                error = "Too many arguments. Usage: lock:release <name> --force.";
                return false;
            }

            lockName = arg;
        }

        if (lockName is null)
        {
            error = "Missing lock name. Usage: lock:release <name> --force.";
            return false;
        }

        try
        {
            KernLockValidation.ValidateName(lockName);
        }
        catch (ArgumentException ex)
        {
            lockName = null;
            error = ex.Message;
            return false;
        }

        if (!forceSpecified)
        {
            lockName = null;
            error = "Refusing to release a distributed lock without '--force'. Usage: lock:release <name> --force.";
            return false;
        }

        return true;
    }
}
