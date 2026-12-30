using Kern.Core;
using Kern.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Mail.Commands;

public sealed class MailTestCommand : IKernCommand
{
    public string Name => "mail:test";

    public string Description => "Send a test email to verify mail transport configuration";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TryParseArguments(context.Arguments, out string? toAddress, out bool enqueue, out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        if (!KernMailValidator.IsValidAddress(toAddress))
        {
            context.Console.MarkupLine("[red]Invalid --to email address.[/]");
            return 1;
        }

        await using AsyncServiceScope scope = context.App.Services.CreateAsyncScope();
        IKernMailer? mailer = scope.ServiceProvider.GetService<IKernMailer>();
        KernMailOptions? options = scope.ServiceProvider.GetService<KernMailOptions>();
        if (mailer is null || options is null)
        {
            Panel warning = new Panel("[yellow]Kern.Mail is not registered in this application.[/]")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Yellow)
                .Header("mail:test");

            context.Console.Write(warning);
            return 1;
        }

        if (options.DefaultFrom is null)
        {
            context.Console.MarkupLine(
                "[red]KernMailOptions.DefaultFrom must be configured before running mail:test.[/]");
            return 1;
        }

        KernMailMessage message = new()
        {
            To = [new KernMailAddress(toAddress!)],
            Subject = "Kern Mail Configuration Test",
            TextBody = "This is a test email sent by 'mail:test' to verify your Kern.Mail configuration.",
            HtmlBody = "<p>This is a test email sent by <code>mail:test</code> to verify your <strong>Kern.Mail</strong> configuration.</p>",
        };

        if (enqueue)
        {
            QueueEnqueueResult queued = await mailer.SendAsync(message, cancellationToken: cancellationToken);
            Panel panel = new Panel(
                $"Queued test email on [bold]{Markup.Escape(options.QueueName)}[/] (job [cyan]{queued.JobId}[/]).")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Green)
                .Header("mail:test");

            context.Console.Write(panel);
            return 0;
        }

        MailSendResult result = await mailer.SendNowAsync(message, cancellationToken);
        string messageIdPart = string.IsNullOrWhiteSpace(result.MessageId)
            ? string.Empty
            : $" (message id: {Markup.Escape(result.MessageId)})";

        Panel sentPanel = new Panel(
            $"Sent test email via [bold]{Markup.Escape(result.TransportName)}[/]{messageIdPart}.")
            .Border(BoxBorder.Rounded)
            .BorderColor(Color.Green)
            .Header("mail:test");

        context.Console.Write(sentPanel);
        return 0;
    }

    private static bool TryParseArguments(
        IReadOnlyList<string> args,
        out string? toAddress,
        out bool enqueue,
        out string? error)
    {
        toAddress = null;
        enqueue = false;
        error = null;

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--to", StringComparison.Ordinal))
            {
                if (toAddress is not null)
                {
                    error = "Duplicate option '--to'. Usage: mail:test --to <address> [--queue].";
                    return false;
                }

                if (i + 1 >= args.Count)
                {
                    error = "Missing value for --to. Usage: mail:test --to <address> [--queue].";
                    return false;
                }

                toAddress = args[++i];
            }
            else if (arg.StartsWith("--to=", StringComparison.Ordinal))
            {
                if (toAddress is not null)
                {
                    error = "Duplicate option '--to'. Usage: mail:test --to <address> [--queue].";
                    return false;
                }

                toAddress = arg["--to=".Length..];
            }
            else if (string.Equals(arg, "--queue", StringComparison.Ordinal))
            {
                if (enqueue)
                {
                    error = "Duplicate option '--queue'. Usage: mail:test --to <address> [--queue].";
                    return false;
                }

                enqueue = true;
            }
            else
            {
                error = $"Unknown option or argument '{arg}'. Usage: mail:test --to <address> [--queue].";
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(toAddress))
        {
            error = "Missing required option --to <address>. Usage: mail:test --to <address> [--queue].";
            return false;
        }

        return true;
    }
}
