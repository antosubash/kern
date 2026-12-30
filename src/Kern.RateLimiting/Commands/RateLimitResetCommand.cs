using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.RateLimiting.Commands;

public sealed class RateLimitResetCommand : IKernCommand
{
    private const int _maxPartitionKeyLength = 256;

    public string Name => "ratelimit:reset";

    public string Description => "Reset all rate limit buckets for a partition key";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(context.Arguments, out string? partitionKey, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        IRateLimitStore? store = context.App.Services.GetService<IRateLimitStore>();
        if (store is null)
        {
            Panel warning = new Panel("[yellow]Kern.RateLimiting is not registered in this application.[/]")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Yellow)
                .Header("ratelimit:reset");

            context.Console.Write(warning);
            return 1;
        }

        await store.EnsureSchemaAsync(cancellationToken);
        bool reset = await store.ResetPartitionAsync(partitionKey!, cancellationToken);

        // Never echo partition keys in confirmation or error output (Rule 14).
        if (!reset)
        {
            context.Console.MarkupLine("[yellow]No rate limit buckets found for the specified partition.[/]");
            return 1;
        }

        context.Console.MarkupLine("[green]Rate limit partition reset.[/]");
        return 0;
    }

    private static bool TryParseArguments(IReadOnlyList<string> args, out string? partitionKey, out string? error)
    {
        partitionKey = null;
        error = null;

        if (args.Count == 0)
        {
            error = "Missing partition key. Usage: ratelimit:reset <partitionKey>.";
            return false;
        }

        if (args.Count > 1)
        {
            error = "Too many arguments. Usage: ratelimit:reset <partitionKey>.";
            return false;
        }

        string candidate = args[0];
        if (candidate.StartsWith('-', StringComparison.Ordinal))
        {
            error = $"Unknown option '{candidate}'. Usage: ratelimit:reset <partitionKey>.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(candidate))
        {
            error = "Partition key must not be empty or whitespace.";
            return false;
        }

        if (candidate.Length > _maxPartitionKeyLength)
        {
            error = $"Partition key length must not exceed {_maxPartitionKeyLength} characters.";
            return false;
        }

        partitionKey = candidate;
        return true;
    }
}
