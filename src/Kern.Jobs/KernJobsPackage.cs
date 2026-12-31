using Kern.Core;
using Kern.Jobs.Commands;

namespace Kern.Jobs;

/// <summary>
/// Installs Kern durable queues, replay-journaled workflows, ticks, and their CLI commands as a single <see cref="IKernPackage"/>.
/// Other packages can contribute jobs, workflows, and ticks via <see cref="KernJobsRegistrarExtensions.Jobs"/>.
/// </summary>
public sealed class KernJobsPackage : IKernPackage
{
    private readonly Action<KernJobsOptions>? _configure;

    public KernJobsPackage(Action<KernJobsOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        KernJobsPackageBuilder packageBuilder = app.Builder<KernJobsPackageBuilder>();
        packageBuilder.IsPackageInstalled = true;

        app.OnAfterRegister(_ =>
        {
            KernJobsOptions options = new();
            _configure?.Invoke(options);

            foreach (Action<KernJobsOptions> contributor in packageBuilder.Contributors)
            {
                contributor(options);
            }

            KernJobsValidator.Validate(options);
        });

        bool runsWorkers = app.Role.RunsWorkers();
        bool isWorkerOnly = app.Role == KernAppRole.Worker;

        app.ConfigureServices(services => services.AddKernJobsCore(
            options =>
            {
                _configure?.Invoke(options);

                foreach (Action<KernJobsOptions> contributor in packageBuilder.Contributors)
                {
                    contributor(options);
                }
            },
            enableHostedServices: runsWorkers,
            forceEmbeddedWorker: isWorkerOnly));

        app.Commands(
            new QueueWorkCommand(),
            new QueueStatusCommand(),
            new QueueFailedCommand(),
            new QueueRetryCommand(),
            new QueueForgetCommand(),
            new QueueBatchCommand(),
            new WorkflowListCommand(),
            new WorkflowStatusCommand(),
            new WorkflowCancelCommand(),
            new ScheduleListCommand(),
            new ScheduleRunCommand());
    }
}

public sealed class KernJobsPackageBuilder
{
    private readonly List<Action<KernJobsOptions>> _contributors = [];

    internal bool IsPackageInstalled { get; set; }

    internal bool HasInstalledCheck { get; set; }

    internal IReadOnlyList<Action<KernJobsOptions>> Contributors => _contributors;

    public void Add(Action<KernJobsOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _contributors.Add(configure);
    }
}

public static class KernJobsRegistrarExtensions
{
    public static KernPackageRegistrar Jobs(this KernPackageRegistrar app, Action<KernJobsOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(app);

        if (configure is null)
        {
            app.AddProblem("Jobs configuration callback must not be null.");
            return app;
        }

        KernJobsPackageBuilder builder = app.Builder<KernJobsPackageBuilder>();
        builder.Add(configure);

        if (!builder.HasInstalledCheck)
        {
            builder.HasInstalledCheck = true;
            app.OnAfterRegister(registrar =>
            {
                if (!builder.IsPackageInstalled)
                {
                    registrar.AddProblem(
                        "Jobs were registered via registrar.Jobs(...), but KernJobsPackage is not installed in Options.Packages.");
                }
            });
        }

        return app;
    }
}
