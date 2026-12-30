using Kern.Core;
using Kern.Observability.Commands;

namespace Kern.Observability;

/// <summary>
/// Installs OpenTelemetry tracing, metrics, logging, and telemetry inspection CLI commands
/// as a single <see cref="IKernPackage"/>.
/// </summary>
public sealed class KernObservabilityPackage : IKernPackage
{
    private readonly Action<KernObservabilityOptions>? _configure;

    public KernObservabilityPackage(Action<KernObservabilityOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.OnAfterRegister(_ =>
        {
            KernObservabilityOptions options = new();
            _configure?.Invoke(options);
            KernObservabilityValidator.Validate(options);
        });

        app.ConfigureBuilder(builder => builder.AddKernObservability(_configure));
        app.Commands(new TelemetryInfoCommand());
    }
}
