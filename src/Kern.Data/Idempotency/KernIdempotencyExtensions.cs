using Kern.Core.Idempotency;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Data.Idempotency;

public static class KernIdempotencyExtensions
{
    public static IServiceCollection AddKernIdempotency(
        this IServiceCollection services,
        Action<KernIdempotencyOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernIdempotencyOptions options = new();
        configure?.Invoke(options);
        KernIdempotencyDataValidator.Validate(options);

        services.TryAddSingleton(TimeProvider.System);
        services.Replace(ServiceDescriptor.Singleton(options));

        if (!string.IsNullOrWhiteSpace(options.PostgresConnectionString))
        {
            string connectionString = options.PostgresConnectionString;
            services.AddSingleton<IIdempotencyStore>(sp =>
                new PostgresIdempotencyStore(
                    connectionString,
                    sp.GetRequiredService<TimeProvider>()));
        }
        else
        {
            services.AddSingleton<IIdempotencyStore>(static sp =>
                new InMemoryIdempotencyStore(sp.GetRequiredService<TimeProvider>()));
        }

        return services;
    }
}
