using Kern.Core;
using Kern.Core.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Observability.Commands;

public sealed class TelemetryInfoCommand : IKernCommand
{
    public string Name => "telemetry:info";

    public string Description => "Inspect configured OpenTelemetry sources, meters, signals, and OTLP destination.";

    public Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        KernObservabilityOptions? options = context.App.Services.GetService<KernObservabilityOptions>();
        if (options is null)
        {
            Panel warning = new Panel("[yellow]Kern.Observability is not registered in this application.[/]")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Yellow)
                .Header("telemetry:info");

            context.Console.Write(warning);
            return Task.FromResult(1);
        }

        Uri? otlpEndpoint = KernObservabilityOptions.ResolveOtlpEndpoint(options, out string? envError);
        string endpointDisplay = envError is not null
            ? "(invalid environment endpoint)"
            : KernObservabilityExtensions.FormatRedactedEndpoint(otlpEndpoint);

        List<string> signals = [];
        if (options.EnableTracing)
        {
            signals.Add("Tracing");
        }

        if (options.EnableMetrics)
        {
            signals.Add("Metrics");
        }

        if (options.EnableLogging)
        {
            signals.Add("Logging");
        }

        List<string> instrumentations = [];
        if (options.EnableAspNetCoreInstrumentation)
        {
            instrumentations.Add("ASP.NET Core");
        }

        if (options.EnableHttpClientInstrumentation)
        {
            instrumentations.Add("HttpClient");
        }

        if (options.EnableNpgsqlInstrumentation)
        {
            instrumentations.Add("Npgsql");
        }

        if (options.EnableRuntimeInstrumentation)
        {
            instrumentations.Add("Runtime");
        }

        string[] sources = [.. KernDiagnostics.AllSourceNames, .. options.AdditionalSources];
        string[] meters = [.. KernDiagnostics.AllMeterNames, .. options.AdditionalMeters];

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Setting")
            .AddColumn("Value");

        table.AddRow("Service Name", Markup.Escape(options.ServiceName));
        table.AddRow("Service Version", Markup.Escape(options.ServiceVersion ?? "(not set)"));
        table.AddRow("Signals", Markup.Escape(FormatList(signals)));
        table.AddRow("Instrumentations", Markup.Escape(FormatList(instrumentations)));
        table.AddRow("OTLP Endpoint", Markup.Escape(endpointDisplay));
        table.AddRow("OTLP Protocol", Markup.Escape(options.OtlpProtocol.ToString()));
        table.AddRow("Excluded Paths", Markup.Escape(FormatList(options.ExcludedPaths)));
        table.AddRow("Sources", Markup.Escape(FormatList(sources)));
        table.AddRow("Meters", Markup.Escape(FormatList(meters)));

        context.Console.Write(table);
        return Task.FromResult(0);
    }

    private static string FormatList(IReadOnlyList<string> items) =>
        items.Count == 0 ? "(none)" : string.Join(", ", items);
}
