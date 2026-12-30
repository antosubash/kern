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
        ValidateRealtimeHubPath(options.RealtimeHubPath);

        services.AddSingleton(options);
        services.AddSingleton(sp => new KernVite(
            sp.GetRequiredService<KernInertiaOptions>().Vite,
            sp.GetRequiredService<IWebHostEnvironment>()));

        return services;
    }

    private static void ValidateRealtimeHubPath(string? hubPath)
    {
        string? error = ValidateRealtimeHubPathError(hubPath);
        if (error is not null)
        {
            throw new ArgumentException(error, nameof(hubPath));
        }
    }

    internal static string? ValidateRealtimeHubPathError(string? hubPath)
    {
        if (hubPath is null)
        {
            return "RealtimeHubPath must not be null.";
        }

        if (!hubPath.StartsWith('/', StringComparison.Ordinal) ||
            hubPath.Length is < 2 or > 128 ||
            hubPath.Any(char.IsWhiteSpace) ||
            hubPath.Contains('?', StringComparison.Ordinal) ||
            hubPath.Contains('#', StringComparison.Ordinal))
        {
            return "RealtimeHubPath must start with '/', be 2..128 characters, and contain no whitespace, '?', or '#'.";
        }

        return null;
    }

    public static IApplicationBuilder UseKernInertia(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<KernInertiaMiddleware>();
    }
}
