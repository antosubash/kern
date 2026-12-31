using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Core.Maintenance.Commands;

/// <summary>
/// Enables cluster-wide maintenance mode (<c>app:down</c>).
/// Refuses plaintext secrets on the command line (Rule 14) and accepts them only via <c>--secret-stdin</c>.
/// Queue workers keep running by default unless <c>--pause-workers</c> is explicitly passed.
/// </summary>
public sealed class AppDownCommand : IKernCommand
{
    private readonly TextReader? _stdin;

    public AppDownCommand(TextReader? stdin = null)
    {
        _stdin = stdin;
    }

    public string Name => "app:down";

    public string Description => "Put the application into cluster-wide maintenance mode (503 Service Unavailable)";

    public async Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        IKernMaintenanceService? service = context.App.Services.GetService<IKernMaintenanceService>();
        if (service is null)
        {
            context.Console.MarkupLine("[red]Maintenance mode is not registered. Add KernMaintenancePackage in Bootstrap/AppOptions.cs.[/]");
            return 1;
        }

        KernMaintenanceOptions options = context.App.Services.GetService<KernMaintenanceOptions>() ?? new KernMaintenanceOptions();
        if (!TryParseArguments(
            context.Arguments,
            options.DefaultRetryAfterSeconds,
            out int retryAfterSeconds,
            out string? message,
            out bool readSecretFromStdin,
            out bool pauseQueueWorkers,
            out string? error))
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(error!)}[/]");
            return 1;
        }

        string? bypassSecret = null;
        if (readSecretFromStdin)
        {
            TextReader reader = _stdin ?? Console.In;
            string? raw = await reader.ReadToEndAsync(cancellationToken);
            bypassSecret = raw.TrimEnd('\r', '\n');
            try
            {
                KernMaintenanceValidation.ValidateBypassSecret(bypassSecret);
            }
            catch (ArgumentException ex)
            {
                context.Console.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
                return 1;
            }
        }

        try
        {
            KernMaintenanceValidation.ValidateRetryAfter(retryAfterSeconds);
            message = KernMaintenanceValidation.NormalizeAndValidateMessage(message);
        }
        catch (ArgumentException ex)
        {
            context.Console.MarkupLine($"[red]{Markup.Escape(ex.Message)}[/]");
            return 1;
        }

        MaintenanceState state = await service.EnableAsync(
            new MaintenanceEnableRequest(
                RetryAfterSeconds: retryAfterSeconds,
                Message: message,
                BypassSecret: bypassSecret,
                PauseQueueWorkers: pauseQueueWorkers),
            cancellationToken);

        string workersStatus = state.PauseQueueWorkers ? "paused" : "running";
        string bypassStatus = state.BypassSecretHash is not null ? "secret configured (SHA-256 stored)" : "none";
        context.Console.MarkupLine(
            $"[yellow]Application is now in maintenance mode[/] (driver: [bold]{Markup.Escape(service.DriverName)}[/], retry-after: {state.RetryAfterSeconds}s, workers: {workersStatus}, bypass: {bypassStatus}).");
        return 0;
    }

    private static bool TryParseArguments(
        IReadOnlyList<string> args,
        int defaultRetryAfterSeconds,
        out int retryAfterSeconds,
        out string? message,
        out bool readSecretFromStdin,
        out bool pauseQueueWorkers,
        out string? error)
    {
        retryAfterSeconds = defaultRetryAfterSeconds;
        message = null;
        readSecretFromStdin = false;
        pauseQueueWorkers = false;
        error = null;

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];

            if (string.Equals(arg, "--secret", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--secret=", StringComparison.OrdinalIgnoreCase))
            {
                error = "Passing secrets on the command line is disallowed (Rule 14). Pipe the secret via stdin with --secret-stdin.";
                return false;
            }

            if (string.Equals(arg, "--secret-stdin", StringComparison.Ordinal))
            {
                readSecretFromStdin = true;
                continue;
            }

            if (string.Equals(arg, "--pause-workers", StringComparison.Ordinal))
            {
                pauseQueueWorkers = true;
                continue;
            }

            if (string.Equals(arg, "--retry", StringComparison.Ordinal))
            {
                if (i + 1 >= args.Count)
                {
                    error = "Missing value for --retry.";
                    return false;
                }

                if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out retryAfterSeconds))
                {
                    error = "Invalid integer value for --retry.";
                    return false;
                }

                continue;
            }

            if (arg.StartsWith("--retry=", StringComparison.Ordinal))
            {
                string raw = arg["--retry=".Length..];
                if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out retryAfterSeconds))
                {
                    error = "Invalid integer value for --retry.";
                    return false;
                }

                continue;
            }

            if (string.Equals(arg, "--message", StringComparison.Ordinal))
            {
                if (i + 1 >= args.Count)
                {
                    error = "Missing value for --message.";
                    return false;
                }

                message = args[++i];
                continue;
            }

            if (arg.StartsWith("--message=", StringComparison.Ordinal))
            {
                message = arg["--message=".Length..];
                continue;
            }

            error = $"Unknown option or unexpected argument '{arg}'. Supported options: --retry <seconds>, --message <text>, --secret-stdin, --pause-workers.";
            return false;
        }

        return true;
    }
}
