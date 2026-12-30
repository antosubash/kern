using Kern.Core;
using Kern.Inertia;
using Kern.Jobs;
using Kern.Realtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Spectre.Console;

namespace Kern.Playground.Packages;

/// <summary>
/// Reference <see cref="IKernPackage"/> demonstrating how a self-contained extension contributes
/// services, routes, commands, jobs, realtime channels, and shared Inertia props in one place.
/// </summary>
public sealed class InspirePackage : IKernPackage
{
    private static readonly string[] _builtInQuotes =
    [
        "Explicit wiring beats hidden magic.",
        "Keep the core small and the defaults safe.",
        "Ship one feature cleanly before starting the next.",
    ];

    private readonly Action<InspireOptions>? _configure;

    public InspirePackage(Action<InspireOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        InspireOptions options = new();
        string? configuredQuote = app.Configuration["INSPIRE_QUOTE"];
        if (!string.IsNullOrWhiteSpace(configuredQuote))
        {
            options.Quotes.Add(configuredQuote);
        }

        _configure?.Invoke(options);

        foreach (string quote in options.Quotes)
        {
            if (string.IsNullOrWhiteSpace(quote))
            {
                app.AddProblem("InspireOptions.Quotes must not contain null, empty, or whitespace entries.");
                break;
            }
        }

        string[] allQuotes = [.. _builtInQuotes, .. options.Quotes.Where(static q => !string.IsNullOrWhiteSpace(q))];
        InspireQuoteProvider provider = new(allQuotes);

        app.ConfigureServices(services => services.AddSingleton(provider));

        app.Web(routes => routes.MapGet("/inspire", (InspireQuoteProvider quotes) => Results.Text(quotes.Pick())));
        app.Api(routes => routes.MapGet("/inspire", (InspireQuoteProvider quotes) => Results.Ok(new { quote = quotes.Pick() })));

        app.Commands(new InspireQuoteCommand(provider));

        app.Jobs(jobs => jobs.RegisterJob<LogQuoteJob, LogQuoteJobHandler>(name: "inspire.log-quote"));
        app.Realtime(realtime => realtime.AddPublicChannel("inspire"));
        app.ShareInertiaProps((httpContext, _) =>
        {
            InspireQuoteProvider quotes = httpContext.RequestServices.GetRequiredService<InspireQuoteProvider>();
            return Task.FromResult(new InertiaProps
            {
                ["inspireQuote"] = quotes.Pick(),
            });
        });
    }
}

public sealed class InspireOptions
{
    public IList<string> Quotes { get; } = [];
}

public sealed class InspireQuoteProvider
{
    private readonly IReadOnlyList<string> _quotes;

    public InspireQuoteProvider(IReadOnlyList<string> quotes)
    {
        ArgumentNullException.ThrowIfNull(quotes);
        if (quotes.Count == 0)
        {
            throw new ArgumentException("At least one quote is required.", nameof(quotes));
        }

        _quotes = quotes;
    }

    public string Pick() => _quotes[^1];
}

public sealed record LogQuoteJob(string Quote) : IKernJob;

public sealed class LogQuoteJobHandler(ILogger<LogQuoteJobHandler> logger) : IKernJobHandler<LogQuoteJob>
{
    public Task HandleAsync(LogQuoteJob job, CancellationToken cancellationToken = default)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Inspire quote logged: {Quote}", job.Quote);
        }

        return Task.CompletedTask;
    }
}

internal sealed class InspireQuoteCommand(InspireQuoteProvider provider) : IKernCommand
{
    public string Name => "inspire:quote";

    public string Description => "Print an inspiring quote from the Inspire package.";

    public Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken = default)
    {
        context.Console.WriteLine(provider.Pick());
        return Task.FromResult(0);
    }
}
