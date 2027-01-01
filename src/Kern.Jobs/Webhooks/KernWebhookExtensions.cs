using Kern.Core.Http;
using Kern.Core.Webhooks;
using Kern.Data.Outbox;
using Kern.Data.Webhooks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Jobs.Webhooks;

public static class KernWebhookExtensions
{
    public static IServiceCollection AddKernWebhooks(
        this IServiceCollection services,
        Action<KernWebhookOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernWebhookOptions options = new();
        configure?.Invoke(options);
        KernWebhookValidator.Validate(options);

        services.AddDataProtection();
        services.TryAddSingleton(TimeProvider.System);
        services.Replace(ServiceDescriptor.Singleton(options));

        services.AddHttpClient(WebhookDefaults.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => WebhookSsrfGuard.CreateSocketsHandler(options.AllowPrivateNetworks))
            .AddKernStandardResilience(resilience =>
                KernHttpResilienceExtensions.ApplyBoundedTimeouts(
                    resilience,
                    options.RequestTimeout,
                    disableRetriesForUnsafeMethods: true));

        if (!string.IsNullOrWhiteSpace(options.PostgresConnectionString))
        {
            string connectionString = options.PostgresConnectionString;
            services.AddSingleton<IWebhookStore>(sp =>
                new PostgresWebhookStore(
                    connectionString,
                    sp.GetRequiredService<TimeProvider>(),
                    sp.GetRequiredService<IDataProtectionProvider>(),
                    options.UseClientClock,
                    options.AllowInsecureHttp));
        }
        else
        {
            services.AddSingleton<IWebhookStore>(sp =>
                new InMemoryWebhookStore(
                    sp.GetRequiredService<TimeProvider>(),
                    sp.GetRequiredService<IDataProtectionProvider>(),
                    options.AllowInsecureHttp));
        }

        services.AddSingleton<KernWebhookDispatcher>();
        services.AddSingleton<IKernWebhookDispatcher>(static sp => sp.GetRequiredService<KernWebhookDispatcher>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IOutboxHandler, WebhookOutboxHandler>());
        return services;
    }
}
