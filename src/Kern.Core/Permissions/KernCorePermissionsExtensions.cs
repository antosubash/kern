using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kern.Core.Permissions;

/// <summary>
/// Core DI registration extensions for multi-node permissions.
/// </summary>
public static class KernCorePermissionsExtensions
{
    /// <summary>
    /// Registers core permission evaluation, management, ASP.NET Core policy provider,
    /// authorization handler, and <see cref="InMemoryPermissionStore"/> fallback (unless another
    /// <see cref="IPermissionStore"/> driver is already registered).
    /// </summary>
    public static IServiceCollection AddKernCorePermissions(
        this IServiceCollection services,
        Action<KernPermissionsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        KernPermissionsOptions options = new();
        configure?.Invoke(options);

        IReadOnlyList<string> errors = options.CollectValidationErrors();
        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }

        return services.AddKernCorePermissions(options);
    }

    /// <summary>
    /// Registers core permission services from a pre-validated <see cref="KernPermissionsOptions"/> instance.
    /// </summary>
    public static IServiceCollection AddKernCorePermissions(
        this IServiceCollection services,
        KernPermissionsOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        services.AddAuthorization();
        services.AddHybridCache();

        services.TryAddSingleton(options);
        services.TryAddSingleton<IPermissionStore>(static sp =>
            new InMemoryPermissionStore(sp.GetService<TimeProvider>()));
        services.TryAddSingleton<KernPermissionService>();
        services.TryAddSingleton<IKernPermissionEvaluator>(static sp =>
            sp.GetRequiredService<KernPermissionService>());
        services.TryAddSingleton<IKernPermissionManager>(static sp =>
            sp.GetRequiredService<KernPermissionService>());

        services.Replace(ServiceDescriptor.Singleton<IAuthorizationPolicyProvider, KernPermissionPolicyProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAuthorizationHandler, KernPermissionAuthorizationHandler>());
        services.AddHostedService<KernPermissionSyncHostedService>();

        return services;
    }
}
