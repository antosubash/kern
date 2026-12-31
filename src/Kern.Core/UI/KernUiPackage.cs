using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;

namespace Kern.Core.UI;

/// <summary>
/// Tracks idempotent registration of shared Rule 16 UI assets and services across packages.
/// </summary>
public sealed class KernUiBuilder
{
    public bool Registered { get; set; }
}

/// <summary>
/// Registers shared Rule 16 UI assets (<c>/vendor/kern-ui/kern-ui.css</c>) and scoped
/// <see cref="KernUiContext"/> services. Idempotent when installed alongside packages such as <c>Kern.Admin</c>.
/// </summary>
public sealed class KernUiPackage : IKernPackage
{
    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.UseKernUi();
    }
}

public static class KernUiExtensions
{
    /// <summary>
    /// Creates an <see cref="IFileProvider"/> serving the embedded <c>kern-ui</c> base stylesheet.
    /// </summary>
    public static IFileProvider CreateAssetFileProvider() =>
        new EmbeddedFileProvider(typeof(KernUiConventions).Assembly, "Kern.Core.Assets");

    /// <summary>
    /// Registers scoped <see cref="IKernUiContextAccessor"/> and <see cref="KernUiContext"/> services.
    /// </summary>
    public static IServiceCollection AddKernUi(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddHttpContextAccessor();
        services.AddDataProtection();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<KernFlashOptions>();
        services.TryAddScoped<IKernUiContextAccessor, KernUiContextAccessor>();
        services.TryAddScoped(static sp => sp.GetRequiredService<IKernUiContextAccessor>().Current);
        services.TryAddScoped<IKernFlash, CookieKernFlash>();
        return services;
    }

    /// <summary>
    /// Idempotently registers <c>/vendor/kern-ui/</c> embedded assets (overridable via <c>wwwroot/vendor/kern-ui/</c>)
    /// and scoped <see cref="KernUiContext"/> services.
    /// </summary>
    public static KernPackageRegistrar UseKernUi(this KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        KernUiBuilder builder = app.Builder<KernUiBuilder>();
        if (builder.Registered)
        {
            return app;
        }

        builder.Registered = true;
        app.Assets(KernUiConventions.AssetNamespace, CreateAssetFileProvider());
        app.ConfigureServices(static services => services.AddKernUi());
        return app;
    }
}
