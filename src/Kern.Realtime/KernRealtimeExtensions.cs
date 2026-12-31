using Kern.Realtime.Drivers;
using Kern.Realtime.Hubs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Kern.Realtime;

public static class KernRealtimeExtensions
{
    public static IServiceCollection AddKernRealtime(
        this IServiceCollection services,
        Action<KernRealtimeOptions> configure) =>
        AddKernRealtimeCore(services, configure, enableBridgeService: true);

    internal static IServiceCollection AddKernRealtimeCore(
        this IServiceCollection services,
        Action<KernRealtimeOptions> configure,
        bool enableBridgeService)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        KernRealtimeOptions options = new();
        configure(options);
        KernRealtimeValidator.Validate(options);

        services.AddSignalR();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);
        services.AddSingleton<KernChannelRegistry>();

        if (options.PostgresConnectionString is not null)
        {
            services.AddSingleton<IRealtimeBackplane>(sp =>
                new PostgresRealtimeBackplane(
                    options.PostgresConnectionString,
                    options,
                    sp.GetRequiredService<TimeProvider>(),
                    sp.GetRequiredService<ILogger<PostgresRealtimeBackplane>>()));
        }
        else
        {
            services.AddSingleton<IRealtimeBackplane, InMemoryRealtimeBackplane>();
        }

        services.AddSingleton<KernRealtimeConnectionTracker>();
        services.AddSingleton<IKernBroadcaster, KernBroadcaster>();
        services.AddSingleton<IKernRealtimeRevoker, KernRealtimeRevoker>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Kern.Core.Notifications.INotificationChannel, Notifications.RealtimeNotificationChannel>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Kern.Data.Outbox.IOutboxHandler, Outbox.RealtimeOutboxHandler>());
        if (enableBridgeService)
        {
            services.AddHostedService<KernRealtimeBridgeService>();
        }

        return services;
    }

    public static IEndpointRouteBuilder MapKernRealtime(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        KernRealtimeOptions options = endpoints.ServiceProvider.GetRequiredService<KernRealtimeOptions>();
        endpoints.MapHub<KernRealtimeHub>(options.HubPath);
        return endpoints;
    }
}
