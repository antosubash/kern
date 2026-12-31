using System.Globalization;
using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Data.Outbox.Commands;

public sealed class OutboxRelayCommand : IKernCommand
{
    public string Name => "outbox:relay";

    public string Description => "Relay committed transactional outbox messages to registered handlers";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (!TryParseArguments(context.Arguments, out bool once, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        KernOutboxOptions options = context.App.Services.GetRequiredService<KernOutboxOptions>();
        KernOutboxRelayService relay = context.App.Services.GetRequiredService<KernOutboxRelayService>();
        TimeProvider timeProvider = context.App.Services.GetRequiredService<TimeProvider>();

        if (once)
        {
            OutboxRelayResult result = await relay.RelayBatchAsync(cancellationToken);
            context.Console.MarkupLine(
                $"[green]{Markup.Escape(FormatSummary(result))}[/]");
            return 0;
        }

        context.Console.MarkupLine("[grey]Outbox relay worker running...[/]");
        using PeriodicTimer timer = new(options.PollInterval, timeProvider);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(cancellationToken))
                {
                    break;
                }

                OutboxRelayResult result = await relay.RelayBatchAsync(cancellationToken);
                if (result.Claimed > 0)
                {
                    context.Console.MarkupLine(
                        $"[grey]{Markup.Escape(FormatSummary(result))}[/]");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }

        return 0;
    }

    private static bool TryParseArguments(IReadOnlyList<string> args, out bool once, out string? error)
    {
        once = false;
        error = null;

        foreach (string arg in args)
        {
            if (string.Equals(arg, "--once", StringComparison.Ordinal))
            {
                once = true;
                continue;
            }

            if (arg.StartsWith("--once=", StringComparison.Ordinal))
            {
                error = "Flag '--once' does not accept a value.";
                return false;
            }

            error = $"Unknown option or argument '{arg}'.";
            return false;
        }

        return true;
    }

    private static string FormatSummary(OutboxRelayResult result) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"Relayed outbox batch: claimed={result.Claimed}, dispatched={result.Dispatched}, retried={result.Retried}, dead_lettered={result.DeadLettered}.");
}
