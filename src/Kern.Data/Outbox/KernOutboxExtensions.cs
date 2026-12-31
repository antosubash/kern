using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Kern.Data.Outbox;

public static class KernOutboxExtensions
{
    public static IServiceCollection AddKernOutbox(
        this IServiceCollection services,
        Action<KernOutboxOptions>? configure = null) =>
        AddKernOutboxCore(services, configure, enableBackgroundRelay: true);

    internal static IServiceCollection AddKernOutboxCore(
        this IServiceCollection services,
        Action<KernOutboxOptions>? configure,
        bool enableBackgroundRelay)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernOutboxOptions options = new();
        configure?.Invoke(options);
        KernOutboxValidator.Validate(options);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);

        if (options.PostgresConnectionString is not null)
        {
            services.AddSingleton<IOutboxStore>(sp =>
                new PostgresOutboxStore(
                    options.PostgresConnectionString,
                    sp.GetRequiredService<TimeProvider>(),
                    options.UseClientClock,
                    options));
        }
        else
        {
            services.AddSingleton(sp =>
                new InMemoryOutboxStore(
                    sp.GetRequiredService<TimeProvider>(),
                    options));
            services.AddSingleton<IOutboxStore>(static sp => sp.GetRequiredService<InMemoryOutboxStore>());
        }

        services.AddSingleton<IKernOutbox, KernOutbox>();
        services.AddSingleton<KernOutboxRelayService>();

        if (enableBackgroundRelay && options.EnableBackgroundRelay)
        {
            services.AddSingleton<IHostedService>(static sp => sp.GetRequiredService<KernOutboxRelayService>());
        }

        return services;
    }
}
