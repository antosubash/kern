using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Core.Events;

/// <summary>
/// Lists all registered domain event listeners in execution order (<c>event:list</c>).
/// </summary>
public sealed class EventListCommand : IKernCommand
{
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public string Name => "event:list";

    public string Description => "List registered domain event listeners in execution order";

    public Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string? eventFilter = null;
        bool asJson = false;

        for (int index = 0; index < context.Arguments.Count; index++)
        {
            string argument = context.Arguments[index];
            if (string.Equals(argument, "--json", StringComparison.Ordinal))
            {
                asJson = true;
                continue;
            }

            if (string.Equals(argument, "--event", StringComparison.Ordinal))
            {
                if (index + 1 >= context.Arguments.Count || string.IsNullOrWhiteSpace(context.Arguments[index + 1]))
                {
                    context.Console.MarkupLine("[red]Missing value for --event option.[/]");
                    return Task.FromResult(1);
                }

                eventFilter = context.Arguments[++index];
                continue;
            }

            if (argument.StartsWith("--event=", StringComparison.Ordinal))
            {
                string value = argument["--event=".Length..];
                if (string.IsNullOrWhiteSpace(value))
                {
                    context.Console.MarkupLine("[red]Missing value for --event option.[/]");
                    return Task.FromResult(1);
                }

                eventFilter = value;
                continue;
            }

            context.Console.MarkupLine($"[red]Unknown option '{Markup.Escape(argument)}'. Supported options: --event <filter>, --json.[/]");
            return Task.FromResult(1);
        }

        KernEventRegistry registry = context.App.Services.GetRequiredService<KernEventRegistry>();
        IReadOnlyList<KernEventListenerDescriptor> descriptors = string.IsNullOrWhiteSpace(eventFilter)
            ? registry.AllDescriptors
            : registry.AllDescriptors
                .Where(d => d.EventName.Contains(eventFilter, StringComparison.OrdinalIgnoreCase))
                .ToArray();

        if (asJson)
        {
            var payload = descriptors.Select(static d => new
            {
                @event = d.EventName,
                listener = d.ListenerName,
                mode = FormatMode(d.Mode),
                queue = d.QueueName,
                source = d.Source == KernEventListenerSource.Package ? "package" : "app",
            });

            context.Console.WriteLine(JsonSerializer.Serialize(payload, _jsonOptions));
            return Task.FromResult(0);
        }

        if (descriptors.Count == 0)
        {
            context.Console.MarkupLine("[yellow]No domain event listeners registered.[/]");
            return Task.FromResult(0);
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Event")
            .AddColumn("Listener")
            .AddColumn("Mode")
            .AddColumn("Queue")
            .AddColumn("Source");

        foreach (KernEventListenerDescriptor descriptor in descriptors)
        {
            table.AddRow(
                Markup.Escape(descriptor.EventName),
                Markup.Escape(descriptor.ListenerName),
                Markup.Escape(FormatMode(descriptor.Mode)),
                Markup.Escape(descriptor.QueueName ?? "-"),
                descriptor.Source == KernEventListenerSource.Package ? "package" : "app");
        }

        context.Console.Write(table);
        return Task.FromResult(0);
    }

    private static string FormatMode(KernEventListenerMode mode) =>
        mode switch
        {
            KernEventListenerMode.AtDispatch => "at-dispatch",
            KernEventListenerMode.Queued => "queued",
            _ => "sync",
        };
}
