using System.Globalization;
using Kern.Core;
using Kern.Core.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Jobs.Webhooks.Commands;

/// <summary>
/// Lists registered outgoing webhook endpoints without exposing signing secrets or URL query strings (Rule 14).
/// </summary>
public sealed class WebhookEndpointsCommand : IKernCommand
{
    public string Name => "webhook:endpoints";

    public string Description => "List registered outgoing webhook endpoints (secrets redacted)";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        IWebhookStore store = context.App.Services.GetRequiredService<IWebhookStore>();
        await store.EnsureSchemaAsync(cancellationToken);

        IReadOnlyList<WebhookEndpointRecord> endpoints = await store.ListEndpointsAsync(
            includeDisabled: true,
            limit: 100,
            cancellationToken);

        Table table = new Table()
            .AddColumn("ID")
            .AddColumn("URL (redacted)")
            .AddColumn("Events")
            .AddColumn("Enabled")
            .AddColumn("Failures");

        foreach (WebhookEndpointRecord endpoint in endpoints)
        {
            table.AddRow(
                endpoint.Id.ToString("D", CultureInfo.InvariantCulture),
                Markup.Escape(WebhookValidation.RedactUrl(endpoint.Url)),
                Markup.Escape(string.Join(", ", endpoint.EventTypes)),
                endpoint.Enabled ? "yes" : "no",
                endpoint.ConsecutiveFailures.ToString(CultureInfo.InvariantCulture));
        }

        context.Console.Write(table);
        context.Console.MarkupLine($"[grey]Driver: {Markup.Escape(store.DriverName)} | Endpoints: {endpoints.Count}[/]");
        return 0;
    }
}

/// <summary>
/// Displays recent outgoing webhook delivery attempt summaries without payloads or response bodies (Rule 14).
/// </summary>
public sealed class WebhookStatusCommand : IKernCommand
{
    public string Name => "webhook:status";

    public string Description => "List recent outgoing webhook delivery attempts (payloads redacted)";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        IWebhookStore store = context.App.Services.GetRequiredService<IWebhookStore>();
        await store.EnsureSchemaAsync(cancellationToken);

        IReadOnlyList<WebhookDeliveryRecord> deliveries = await store.ListDeliveriesAsync(
            endpointId: null,
            limit: 50,
            cancellationToken);

        Table table = new Table()
            .AddColumn("ID")
            .AddColumn("Event")
            .AddColumn("Status")
            .AddColumn("Attempts")
            .AddColumn("HTTP")
            .AddColumn("Error Type");

        foreach (WebhookDeliveryRecord delivery in deliveries)
        {
            table.AddRow(
                delivery.Id.ToString("D", CultureInfo.InvariantCulture),
                Markup.Escape(delivery.EventType),
                delivery.Status.ToString(),
                $"{delivery.Attempts}/{delivery.MaxAttempts}",
                delivery.LastStatusCode?.ToString(CultureInfo.InvariantCulture) ?? "-",
                Markup.Escape(delivery.LastErrorType ?? "-"));
        }

        context.Console.Write(table);
        context.Console.MarkupLine($"[grey]Driver: {Markup.Escape(store.DriverName)} | Recent deliveries: {deliveries.Count}[/]");
        return 0;
    }
}
