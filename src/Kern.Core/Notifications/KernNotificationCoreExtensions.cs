using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Core.Notifications;

public static class KernNotificationCoreExtensions
{
    public static IServiceCollection AddKernNotificationsCore(
        this IServiceCollection services,
        Action<KernNotificationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernNotificationOptions options = new();
        configure?.Invoke(options);

        IReadOnlyList<string> errors = KernNotificationValidation.CollectOptionErrors(options);
        if (errors.Count > 0)
        {
            throw new InvalidOperationException($"Invalid Kern notification options: {string.Join(" ", errors)}");
        }

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);
        services.TryAddSingleton<INotificationStore>(sp =>
            new InMemoryNotificationStore(
                sp.GetRequiredService<TimeProvider>(),
                options));
        services.TryAddEnumerable(ServiceDescriptor.Scoped<INotificationChannel, DatabaseNotificationChannel>());
        services.TryAddScoped<IKernNotifier, KernNotifier>();
        return services;
    }
}
