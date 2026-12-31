using Kern.Core;
using Kern.Data.Outbox.Commands;

namespace Kern.Data.Outbox;

/// <summary>
/// Installs the multi-node transactional outbox (<see cref="IKernOutbox"/>, <see cref="IOutboxStore"/>,
/// <see cref="KernOutboxRelayService"/>, and <c>outbox:*</c> CLI commands) as a single <see cref="IKernPackage"/>.
/// </summary>
public sealed class KernOutboxPackage : IKernPackage
{
    private readonly Action<KernOutboxOptions>? _configure;

    public KernOutboxPackage(Action<KernOutboxOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.OnAfterRegister(registrar =>
        {
            KernOutboxOptions options = new();
            _configure?.Invoke(options);
            foreach (string error in KernOutboxValidator.CollectErrors(options))
            {
                registrar.AddProblem(error);
            }
        });

        bool runsWorkers = app.Role.RunsWorkers();
        app.ConfigureServices(services => services.AddKernOutboxCore(_configure, enableBackgroundRelay: runsWorkers));
        app.Commands(
            new OutboxStatusCommand(),
            new OutboxRelayCommand());
    }
}
