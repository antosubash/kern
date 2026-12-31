using Kern.Core;
using Kern.Core.Notifications;
using Kern.Jobs.Batches;
using Kern.Jobs.Commands;
using Kern.Jobs.Drivers;
using Kern.Jobs.Notifications;
using Kern.Jobs.Scheduling;
using Kern.Jobs.Ticks;
using Kern.Jobs.Worker;
using Kern.Jobs.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Jobs;

public static class KernJobsExtensions
{
    public static IServiceCollection AddKernJobs(
        this IServiceCollection services,
        Action<KernJobsOptions> configure) =>
        AddKernJobsCore(services, configure, enableHostedServices: true, forceEmbeddedWorker: false);

    internal static IServiceCollection AddKernJobsCore(
        this IServiceCollection services,
        Action<KernJobsOptions> configure,
        bool enableHostedServices,
        bool forceEmbeddedWorker)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        KernJobsOptions options = new();
        configure(options);
        KernJobsValidator.Validate(options);

        KernJobRegistration[] internalJobs =
        [
            new KernJobRegistration(
                WorkflowAdvanceJob.JobName,
                typeof(WorkflowAdvanceJob),
                typeof(WorkflowAdvanceJobHandler),
                new KernJobOptions
                {
                    Queue = options.DefaultQueue,
                    MaxAttempts = 3,
                }),
            new KernJobRegistration(
                BatchEnvelopeJob.JobName,
                typeof(BatchEnvelopeJob),
                typeof(BatchEnvelopeJobHandler),
                new KernJobOptions
                {
                    Queue = options.DefaultQueue,
                    MaxAttempts = 3,
                }),
            new KernJobRegistration(
                SendNotificationJob.JobName,
                typeof(SendNotificationJob),
                typeof(SendNotificationJobHandler),
                new KernJobOptions
                {
                    Queue = options.DefaultQueue,
                    MaxAttempts = 5,
                }),
        ];

        KernJobRegistry registry = new(options, internalJobs);
        KernWorkflowRegistry workflowRegistry = new(options);
        KernScheduleRegistry scheduleRegistry = new(options, registry);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);
        services.AddSingleton(registry);
        services.AddSingleton(workflowRegistry);
        services.AddSingleton(scheduleRegistry);
        services.AddScoped<KernJobExecutionContext>();

        foreach (KernJobRegistration registration in options.Jobs)
        {
            Type serviceType = typeof(IKernJobHandler<>).MakeGenericType(registration.JobType);
            services.TryAddScoped(serviceType, registration.HandlerType);
        }

        foreach (Type middlewareType in options.MiddlewareTypes)
        {
            services.TryAddScoped(middlewareType);
        }

        services.TryAddScoped<IKernJobHandler<WorkflowAdvanceJob>, WorkflowAdvanceJobHandler>();
        services.TryAddScoped<IKernJobHandler<BatchEnvelopeJob>, BatchEnvelopeJobHandler>();
        services.TryAddScoped<IKernJobHandler<SendNotificationJob>, SendNotificationJobHandler>();

        foreach (KernWorkflowRegistration registration in options.Workflows)
        {
            Type serviceType = typeof(IKernWorkflowHandler<>).MakeGenericType(registration.WorkflowType);
            services.TryAddScoped(serviceType, registration.HandlerType);
        }

        if (options.PostgresConnectionString is not null)
        {
            services.AddSingleton<IQueueDriver>(serviceProvider =>
                new PostgresQueueDriver(
                    options.PostgresConnectionString,
                    serviceProvider.GetRequiredService<TimeProvider>(),
                    options.UseClientClock));

            services.AddSingleton<IJobBatchStore>(serviceProvider =>
                new PostgresJobBatchStore(
                    options.PostgresConnectionString,
                    serviceProvider.GetRequiredService<TimeProvider>(),
                    options.UseClientClock));

            services.AddSingleton<IWorkflowStore>(serviceProvider =>
                new PostgresWorkflowStore(
                    options.PostgresConnectionString,
                    serviceProvider.GetRequiredService<TimeProvider>(),
                    options.UseClientClock));

            services.AddSingleton<IScheduleStore>(serviceProvider =>
                new PostgresScheduleStore(
                    options.PostgresConnectionString,
                    serviceProvider.GetRequiredService<TimeProvider>(),
                    options.UseClientClock));
        }
        else
        {
            services.AddSingleton<IQueueDriver, InMemoryQueueDriver>();
            services.AddSingleton<IJobBatchStore, InMemoryJobBatchStore>();
            services.AddSingleton<IWorkflowStore, InMemoryWorkflowStore>();
            services.AddSingleton<IScheduleStore, InMemoryScheduleStore>();
        }

        services.AddSingleton<IKernQueue, KernQueue>();
        services.AddSingleton<IKernJobBatches, KernJobBatches>();
        services.AddSingleton<IKernWorkflowEngine, KernWorkflowEngine>();
        services.AddSingleton<IKernScheduler, KernScheduler>();
        services.AddSingleton<KernQueueWorker>();
        services.TryAddScoped<INotificationDispatcher, QueueNotificationDispatcher>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Kern.Data.Outbox.IOutboxHandler, Outbox.JobOutboxHandler>());
        services.TryAddScoped<Kern.Data.Events.IKernQueuedEventOutboxStager, Events.KernQueuedEventOutboxStager>();

        if (enableHostedServices)
        {
            if (options.EnableEmbeddedWorker || forceEmbeddedWorker)
            {
                services.AddHostedService<KernQueueWorkerHostedService>();
            }

            if (options.Ticks.Count > 0)
            {
                services.AddHostedService<KernTickHostedService>();
            }

            if (options.Schedules.Count > 0)
            {
                services.AddHostedService<KernSchedulerHostedService>();
            }
        }

        return services;
    }

    public static KernOptions AddKernJobCommands(this KernOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.Commands.Add(new QueueWorkCommand());
        options.Commands.Add(new QueueStatusCommand());
        options.Commands.Add(new QueueFailedCommand());
        options.Commands.Add(new QueueRetryCommand());
        options.Commands.Add(new QueueForgetCommand());
        options.Commands.Add(new QueueBatchCommand());

        return options;
    }

    public static KernOptions AddKernWorkflowCommands(this KernOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.Commands.Add(new WorkflowListCommand());
        options.Commands.Add(new WorkflowStatusCommand());
        options.Commands.Add(new WorkflowCancelCommand());

        return options;
    }

    public static KernOptions AddKernScheduleCommands(this KernOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        options.Commands.Add(new ScheduleListCommand());
        options.Commands.Add(new ScheduleRunCommand());

        return options;
    }
}
