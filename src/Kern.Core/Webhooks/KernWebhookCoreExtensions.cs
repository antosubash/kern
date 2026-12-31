using Kern.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Core.Webhooks;

/// <summary>
/// Minimal DI and middleware helpers for apps that only use incoming webhook signature verification
/// without durable outgoing delivery (<c>KernWebhookPackage</c>).
/// </summary>
public static class KernWebhookCoreExtensions
{
    public static IServiceCollection AddKernWebhookVerification(
        this IServiceCollection services,
        Action<KernWebhookOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        KernWebhookOptions options = new();
        configure(options);
        KernWebhookValidator.Validate(options);

        services.TryAddSingleton(TimeProvider.System);
        services.Replace(ServiceDescriptor.Singleton(options));
        return services;
    }

    public static IApplicationBuilder UseKernWebhookBuffering(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<KernWebhookBufferingMiddleware>();
    }
}
