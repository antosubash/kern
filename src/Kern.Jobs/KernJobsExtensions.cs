using Kern.Core;
using Kern.Jobs.Commands;
using Kern.Jobs.Drivers;
using Kern.Jobs.Ticks;
using Kern.Jobs.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Jobs;

public static class KernJobsExtensions
{
    public static IServiceCollection AddKernJobs(
        this IServiceCollection services,
        Action<KernJobsOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        KernJobsOptions options = new();
        configure(options);
        KernJobsValidator.Validate(options);

        KernJobRegistry registry = new(options);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);
        services.AddSingleton(registry);

        foreach (KernJobRegistration registration in options.Jobs)
        {
            Type serviceType = typeof(IKernJobHandler<>).MakeGenericType(registration.JobType);
            services.TryAddScoped(serviceType, registration.HandlerType);
        }

        if (options.PostgresConnectionString is not null)
        {
            services.AddSingleton<IQueueDriver>(serviceProvider =>
                new PostgresQueueDriver(
                    options.PostgresConnectionString,
                    serviceProvider.GetRequiredService<TimeProvider>(),
                    options.UseClientClock));
        }
        else
        {
            services.AddSingleton<IQueueDriver, InMemoryQueueDriver>();
        }

        services.AddSingleton<IKernQueue, KernQueue>();
        services.AddSingleton<KernQueueWorker>();

        if (options.Ticks.Count > 0)
        {
            services.AddHostedService<KernTickHostedService>();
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

        return options;
    }
}
