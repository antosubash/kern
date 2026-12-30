using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Inertia;

public static class KernInertiaExtensions
{
    public static IServiceCollection AddKernInertia(
        this IServiceCollection services,
        Action<KernInertiaOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernInertiaOptions options = new();
        configure?.Invoke(options);

        services.AddSingleton(options);
        services.AddSingleton(sp => new KernVite(
            sp.GetRequiredService<KernInertiaOptions>().Vite,
            sp.GetRequiredService<IWebHostEnvironment>()));

        return services;
    }

    public static IApplicationBuilder UseKernInertia(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<KernInertiaMiddleware>();
    }
}
