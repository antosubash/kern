using Amazon.S3;
using Kern.Storage.Drivers;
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

        if (options.RegisterHealthCheck)
        {
            services.AddHealthChecks()
                .AddCheck<KernStorageHealthCheck>("kern_storage");
        }

        return services;
    }
}
