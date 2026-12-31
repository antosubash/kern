using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Core.Signing;

public static class KernSigningExtensions
{
    public static IServiceCollection AddKernSigning(
        this IServiceCollection services,
        Action<KernSigningOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernSigningOptions options = new();
        configure?.Invoke(options);
        KernSigningValidation.ValidateOptions(options);

        services.AddDataProtection();
        services.TryAddSingleton(TimeProvider.System);
        services.Replace(ServiceDescriptor.Singleton(options));
        services.TryAddSingleton<IKernUrlSigner, KernUrlSigner>();

        return services;
    }
}

/// <summary>
/// Installs multi-node signed URL generation and verification (<see cref="IKernUrlSigner"/> and
/// <see cref="KernSigningEndpointExtensions.RequireValidSignature(Microsoft.AspNetCore.Builder.RouteHandlerBuilder, bool, bool)"/>).
/// </summary>
public sealed class KernSigningPackage : IKernPackage
{
    private readonly Action<KernSigningOptions>? _configure;

    public KernSigningPackage(Action<KernSigningOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.OnAfterRegister(_ =>
        {
            KernSigningOptions options = new();
            _configure?.Invoke(options);
            KernSigningValidation.ValidateOptions(options);
        });

        app.ConfigureServices(services => services.AddKernSigning(_configure));
    }
}
