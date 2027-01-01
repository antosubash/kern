using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;

namespace Kern.Core.UI;

/// <summary>
/// Tracks idempotent registration of shared Rule 16 UI assets, brand tokens, and services across packages.
/// </summary>
public sealed class KernUiBuilder
{
    public bool Registered { get; set; }

    public KernBrand Brand { get; set; } = KernBrand.Default;
}

/// <summary>
/// Registers shared Rule 16 UI assets (<c>/vendor/kern-ui/kern-ui.css</c>, <c>kern-frame.css</c>,
/// <c>kern-parts.css</c>), brand token stylesheet (<c>/_kern/theme.css</c>), arrival motif
/// (<c>/_kern/kolam.svg</c>), and scoped <see cref="KernUiContext"/> services.
/// Idempotent when installed alongside contrib packages such as <c>Kern.Contrib.Admin</c>.
/// </summary>
public sealed class KernUiPackage : IKernPackage
{
    private readonly KernBrand? _brand;

    public KernUiPackage(KernBrand? brand = null)
    {
        _brand = brand;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.UseKernUi(_brand);
    }
}

public static class KernUiExtensions
{
    /// <summary>
    /// Creates an <see cref="IFileProvider"/> serving the embedded <c>kern-ui</c> stylesheets.
    /// </summary>
    public static IFileProvider CreateAssetFileProvider() =>
        new EmbeddedFileProvider(typeof(KernUiConventions).Assembly, "Kern.Core.Assets");

    /// <summary>
    /// Registers scoped <see cref="IKernUiContextAccessor"/>, <see cref="KernUiContext"/>,
    /// <see cref="KernBrand"/>, <see cref="KernThemeStylesheet"/>, and <see cref="KernKolam"/> services.
    /// </summary>
    public static IServiceCollection AddKernUi(this IServiceCollection services, KernBrand? brand = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernBrand resolvedBrand = brand ?? KernBrand.Default;
        KernKolam kolam = KernKolam.ForName(resolvedBrand.Name);
        KernThemeStylesheet stylesheet = KernThemeStylesheet.FromTokens(
            resolvedBrand.Tokens,
            kolamHref: resolvedBrand.EnableKolam ? kolam.Href : null);

        services.AddHttpContextAccessor();
        services.AddDataProtection();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<KernFlashOptions>();
        services.TryAddSingleton(resolvedBrand);
        services.TryAddSingleton(kolam);
        services.TryAddSingleton(stylesheet);
        services.TryAddScoped<IKernUiContextAccessor, KernUiContextAccessor>();
        services.TryAddScoped(static sp => sp.GetRequiredService<IKernUiContextAccessor>().Current);
        services.TryAddScoped<IKernFlash, CookieKernFlash>();
        return services;
    }

    /// <summary>
    /// Idempotently registers <c>/vendor/kern-ui/</c> embedded assets, <c>/_kern/theme.css</c>,
    /// <c>/_kern/kolam.svg</c>, and scoped <see cref="KernUiContext"/> services.
    /// </summary>
    public static KernPackageRegistrar UseKernUi(this KernPackageRegistrar app, KernBrand? brand = null)
    {
        ArgumentNullException.ThrowIfNull(app);

        KernUiBuilder builder = app.Builder<KernUiBuilder>();
        if (brand is not null)
        {
            builder.Brand = brand;
        }

        if (builder.Registered)
        {
            return app;
        }

        builder.Registered = true;
        app.Assets(KernUiConventions.AssetNamespace, CreateAssetFileProvider());
        app.ConfigureServices(services => services.AddKernUi(builder.Brand));

        app.OnAfterRegister(registrar =>
        {
            try
            {
                builder.Brand.Validate();
            }
            catch (ArgumentException ex)
            {
                registrar.AddProblem($"Invalid KernBrand configuration: {ex.Message}");
            }
        });

        app.Bare(static endpoints =>
        {
            endpoints.MapGet(KernThemeStylesheet.AssetPath, static (HttpRequest request, KernThemeStylesheet stylesheet) =>
            {
                string version = request.Query["v"].ToString();
                return KernThemeStylesheet.CreateHashedResult(
                    stylesheet.Body,
                    "text/css; charset=utf-8",
                    string.Equals(version, stylesheet.Digest, StringComparison.Ordinal));
            })
            .AllowAnonymous()
            .ExcludeFromDescription();

            endpoints.MapGet(KernKolam.AssetPath, static (HttpRequest request, KernKolam kolam) =>
            {
                string version = request.Query["v"].ToString();
                return KernThemeStylesheet.CreateHashedResult(
                    kolam.Body,
                    "image/svg+xml",
                    string.Equals(version, kolam.Digest, StringComparison.Ordinal));
            })
            .AllowAnonymous()
            .ExcludeFromDescription();
        });

        return app;
    }
}
