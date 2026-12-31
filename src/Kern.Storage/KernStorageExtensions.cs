using Amazon.S3;
using Kern.Storage.Drivers;
using Kern.Storage.Uploads;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Storage;

public static class KernStorageExtensions
{
    public static IServiceCollection AddKernStorage(
        this IServiceCollection services,
        Action<KernStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernStorageOptions options = new();
        configure?.Invoke(options);
        KernStorageValidator.Validate(options);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);

        KernStorageDriver driver = options.ResolveDriver();
        switch (driver)
        {
            case KernStorageDriver.S3:
                services.AddSingleton<IKernStorage>(sp =>
                {
                    IAmazonS3? existingClient = sp.GetService<IAmazonS3>();
                    TimeProvider timeProvider = sp.GetRequiredService<TimeProvider>();
                    return existingClient is not null
                        ? new S3Storage(options, existingClient, ownsClient: false, timeProvider)
                        : new S3Storage(options, timeProvider);
                });
                break;

            case KernStorageDriver.Local:
                services.AddSingleton<IKernStorage>(sp =>
                    new LocalFileStorage(options, sp.GetRequiredService<TimeProvider>()));
                break;

            case KernStorageDriver.InMemory:
            default:
                services.AddSingleton<IKernStorage>(sp =>
                    new InMemoryStorage(options, sp.GetRequiredService<TimeProvider>()));
                break;
        }

        if (!string.IsNullOrWhiteSpace(options.PostgresConnectionString))
        {
            string connectionString = options.PostgresConnectionString;
            services.TryAddSingleton<IPendingUploadStore>(sp =>
                new PostgresPendingUploadStore(connectionString, sp.GetRequiredService<TimeProvider>()));
        }
        else
        {
            services.TryAddSingleton<IPendingUploadStore>(sp =>
                new InMemoryPendingUploadStore(sp.GetRequiredService<TimeProvider>()));
        }

        services.TryAddSingleton<IKernUploadCoordinator>(sp =>
            new KernUploadCoordinator(
                sp.GetRequiredService<IKernStorage>(),
                sp.GetRequiredService<IPendingUploadStore>(),
                options,
                sp.GetRequiredService<TimeProvider>()));

        services.TryAddEnumerable(ServiceDescriptor.Singleton<Kern.Core.Health.IKernDoctorCheck, StorageDoctorCheck>());

        if (options.RegisterHealthCheck)
        {
            services.AddHealthChecks()
                .AddCheck<KernStorageHealthCheck>("kern_storage", tags: [Kern.Core.Health.KernHealthTags.Ready]);
        }

        return services;
    }
}
