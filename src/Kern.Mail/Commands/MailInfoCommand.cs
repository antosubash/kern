using System.Globalization;
using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Mail.Commands;

public sealed class MailInfoCommand : IKernCommand
{
    public string Name => "mail:info";

    public string Description => "Display transactional mail transport and queue configuration";

    public Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Arguments.Count > 0)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Unknown option or argument '{context.Arguments[0]}'. Usage: mail:info.")}[/]");
            return Task.FromResult(1);
        }

        IMailTransport? transport = context.App.Services.GetService<IMailTransport>();
        KernMailOptions? options = context.App.Services.GetService<KernMailOptions>();
        if (transport is null || options is null)
        {
            Panel warning = new Panel("[yellow]Kern.Mail is not registered in this application.[/]")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Yellow)
                .Header("mail:info");

            context.Console.Write(warning);
            return Task.FromResult(1);
        }

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Setting")
            .AddColumn("Value");

        table.AddRow("Transport", Markup.Escape(transport.TransportName));
        table.AddRow("Default Sender", options.DefaultFrom is null ? "(not set)" : "configured (redacted)");
        table.AddRow("Queue", Markup.Escape(options.QueueName));
        table.AddRow("Max Attempts", Markup.Escape(options.MaxAttempts.ToString(CultureInfo.InvariantCulture)));
        table.AddRow("Max Recipients", Markup.Escape(options.MaxRecipientsPerMessage.ToString(CultureInfo.InvariantCulture)));
        table.AddRow("Max Body Bytes", Markup.Escape(options.MaxBodyBytes.ToString(CultureInfo.InvariantCulture)));

        if (options.Smtp is not null)
        {
            table.AddRow("SMTP Host", Markup.Escape($"{options.Smtp.Host}:{options.Smtp.Port.ToString(CultureInfo.InvariantCulture)}"));
            table.AddRow("SMTP Security", Markup.Escape(options.Smtp.Security.ToString()));
            table.AddRow("SMTP Auth", string.IsNullOrWhiteSpace(options.Smtp.Username) ? "none" : "configured (redacted)");
        }
        else if (options.HttpApi is not null)
        {
            table.AddRow("HTTP Provider", Markup.Escape(options.HttpApi.Provider.ToString()));
            table.AddRow("HTTP Endpoint", Markup.Escape(KernMailValidator.FormatRedactedEndpoint(options.HttpApi.Endpoint)));
            table.AddRow("HTTP Auth", "configured (redacted)");
        }

        context.Console.Write(table);
        return Task.FromResult(0);
    }
}
