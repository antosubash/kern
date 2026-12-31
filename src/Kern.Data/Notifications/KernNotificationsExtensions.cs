using Kern.Core.Notifications;
using Kern.Data.Notifications.Outbox;
using Kern.Data.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Data.Notifications;

public static class KernNotificationsExtensions
{
    public static IServiceCollection AddKernNotifications(
        this IServiceCollection services,
        Action<KernNotificationsDataOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernNotificationsDataOptions options = new();
        configure?.Invoke(options);
        KernNotificationsValidator.Validate(options);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);
        services.AddSingleton(options.Core);

        if (options.PostgresConnectionString is not null)
        {
            services.AddSingleton<INotificationStore>(sp =>
                new PostgresNotificationStore(
                    options.PostgresConnectionString,
                    sp.GetRequiredService<TimeProvider>(),
                    options.UseClientClock,
                    options.Core));
        }
        else
        {
            services.AddSingleton(sp =>
                new InMemoryNotificationStore(
                    sp.GetRequiredService<TimeProvider>(),
                    options.Core));
            services.AddSingleton<INotificationStore>(static sp => sp.GetRequiredService<InMemoryNotificationStore>());
        }

        services.TryAddEnumerable(ServiceDescriptor.Scoped<INotificationChannel, DatabaseNotificationChannel>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IOutboxHandler, NotificationOutboxHandler>());
        services.TryAddScoped<IKernNotifier, KernNotifier>();

        return services;
    }
}
