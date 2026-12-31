using Kern.Jobs.Middleware;
using Kern.Jobs.Scheduling;
using Kern.Jobs.Ticks;
using Kern.Jobs.Workflows;

namespace Kern.Jobs;

public sealed class KernJobsOptions
{
    public string DefaultQueue { get; set; } = "default";

    public string WorkerId { get; set; } = $"{Environment.MachineName}-{Guid.NewGuid():N}";

    public int MaxConcurrency { get; set; } = 4;

    public int BatchSize { get; set; } = 8;

    public TimeSpan Lease { get; set; } = TimeSpan.FromSeconds(60);

    public TimeSpan Heartbeat { get; set; } = TimeSpan.FromSeconds(15);

    public TimeSpan ReapInterval { get; set; } = TimeSpan.FromSeconds(15);

    public TimeSpan IdlePollMin { get; set; } = TimeSpan.FromMilliseconds(100);

    public TimeSpan IdlePollMax { get; set; } = TimeSpan.FromSeconds(2);

    public TimeSpan SchedulePollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Runs <see cref="Worker.KernQueueWorker"/> as a hosted service inside this process.
    /// Automatically enabled when running with <c>--role worker</c>; defaults to <c>false</c> for
    /// backward compatibility on <c>--role all</c> monoliths that invoke <c>queue:work</c> separately.
    /// </summary>
    public bool EnableEmbeddedWorker { get; set; }

    /// <summary>
    /// Maximum time to wait for in-flight jobs to complete on shutdown before cancelling them
    /// and explicitly releasing their leases with <c>preserveAttempt: true</c>.
    /// </summary>
    public TimeSpan ShutdownDrainTimeout { get; set; } = TimeSpan.FromSeconds(25);

    /// <summary>
    /// When set, registers the durable multi-node PostgreSQL driver; when null, registers the in-memory driver for tests and zero-config local dev.
    /// </summary>
    public string? PostgresConnectionString { get; set; }

    /// <summary>
    /// Uses the injected <see cref="TimeProvider"/> instead of PostgreSQL <c>now()</c>. Intended strictly for deterministic tests.
    /// </summary>
    public bool UseClientClock { get; set; }

    public IList<KernJobRegistration> Jobs { get; } = [];

    public IList<KernWorkflowRegistration> Workflows { get; } = [];

    public IList<KernScheduleRegistration> Schedules { get; } = [];

    public IList<KernTick> Ticks { get; } = [];

    public IList<Type> MiddlewareTypes { get; } = [];

    public KernJobsOptions UseMiddleware<TMiddleware>()
        where TMiddleware : class, IKernJobMiddleware
    {
        MiddlewareTypes.Add(typeof(TMiddleware));
        return this;
    }

    public KernJobsOptions RegisterJob<TJob, THandler>(
        string? name = null,
        Action<KernJobOptions>? configure = null)
        where TJob : IKernJob
        where THandler : class, IKernJobHandler<TJob>
    {
        KernJobOptions jobOptions = new() { Queue = DefaultQueue };
        configure?.Invoke(jobOptions);
#pragma warning disable CA1308 // Job names are constrained to lowercase by KernJobsValidator.
        string resolvedName = name ?? (typeof(TJob).FullName ?? typeof(TJob).Name).ToLowerInvariant();
#pragma warning restore CA1308
        Jobs.Add(new KernJobRegistration(resolvedName, typeof(TJob), typeof(THandler), jobOptions));
        return this;
    }

    public KernJobsOptions RegisterWorkflow<TWorkflow, THandler>(
        string? name = null,
        Action<KernWorkflowOptions>? configure = null)
        where TWorkflow : IKernWorkflow
        where THandler : class, IKernWorkflowHandler<TWorkflow>
    {
        KernWorkflowOptions workflowOptions = new() { Queue = DefaultQueue };
        configure?.Invoke(workflowOptions);
#pragma warning disable CA1308 // Workflow names are constrained to lowercase by KernJobsValidator.
        string resolvedName = name ?? (typeof(TWorkflow).FullName ?? typeof(TWorkflow).Name).ToLowerInvariant();
#pragma warning restore CA1308
        Workflows.Add(new KernWorkflowRegistration(resolvedName, typeof(TWorkflow), typeof(THandler), workflowOptions));
        return this;
    }

    public KernJobsOptions Schedule<TJob>(
        string name,
        string cronExpression,
        Func<IServiceProvider, TJob> factory,
        string? timeZone = null,
        Action<KernScheduleOptions>? configure = null)
        where TJob : IKernJob
    {
        KernScheduleOptions scheduleOptions = new();
        if (timeZone is not null)
        {
            scheduleOptions.TimeZone = timeZone;
        }

        configure?.Invoke(scheduleOptions);

        Func<IServiceProvider, IKernJob> wrappedFactory = factory is null
            ? null!
            : serviceProvider => factory(serviceProvider);

        Schedules.Add(new KernScheduleRegistration(
            name,
            cronExpression,
            typeof(TJob),
            wrappedFactory,
            scheduleOptions));
        return this;
    }
}
