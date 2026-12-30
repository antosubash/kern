using Kern.Core;
using Microsoft.AspNetCore.Http;

namespace Kern.Inertia;

/// <summary>
/// Installs Inertia v3 services, Vite integration, and middleware as a single <see cref="IKernPackage"/>.
/// Other packages can contribute shared props via <see cref="KernInertiaRegistrarExtensions.ShareInertiaProps"/>.
/// </summary>
public sealed class KernInertiaPackage : IKernPackage
{
    private readonly Action<KernInertiaOptions>? _configure;

    public KernInertiaPackage(Action<KernInertiaOptions>? configure = null)
    {
        _configure = configure;
    }

    public void Register(KernPackageRegistrar app)
    {
        ArgumentNullException.ThrowIfNull(app);

        KernInertiaPackageBuilder packageBuilder = app.Builder<KernInertiaPackageBuilder>();
        packageBuilder.IsPackageInstalled = true;

        app.OnAfterRegister(registrar =>
        {
            KernInertiaOptions options = new();
            _configure?.Invoke(options);
            string? hubPathError = KernInertiaExtensions.ValidateRealtimeHubPathError(options.RealtimeHubPath);
            if (hubPathError is not null)
            {
                registrar.AddProblem(hubPathError);
            }
        });

        app.ConfigureServices(services => services.AddKernInertia(options =>
        {
            _configure?.Invoke(options);

            if (packageBuilder.SharedProps.Count == 0)
            {
                return;
            }

            Func<HttpContext, CancellationToken, Task<InertiaProps>>? appShare = options.Share;
            IReadOnlyList<Func<HttpContext, CancellationToken, Task<InertiaProps>>> contributors =
                [.. packageBuilder.SharedProps];

            options.Share = async (httpContext, cancellationToken) =>
            {
                InertiaProps merged = [];

                foreach (Func<HttpContext, CancellationToken, Task<InertiaProps>> contributor in contributors)
                {
                    InertiaProps? contributed = await contributor(httpContext, cancellationToken);
                    if (contributed is null)
                    {
                        continue;
                    }

                    foreach (KeyValuePair<string, object?> entry in contributed)
                    {
                        merged[entry.Key] = entry.Value;
                    }
                }

                if (appShare is not null)
                {
                    InertiaProps? appProps = await appShare(httpContext, cancellationToken);
                    if (appProps is not null)
                    {
                        foreach (KeyValuePair<string, object?> entry in appProps)
                        {
                            merged[entry.Key] = entry.Value;
                        }
                    }
                }

                return merged;
            };
        }));

        app.ConfigureMiddleware(static webApp => webApp.UseKernInertia());
    }
}

public sealed class KernInertiaPackageBuilder
{
    private readonly List<Func<HttpContext, CancellationToken, Task<InertiaProps>>> _sharedProps = [];

    internal bool IsPackageInstalled { get; set; }

    internal bool HasInstalledCheck { get; set; }

    internal IReadOnlyList<Func<HttpContext, CancellationToken, Task<InertiaProps>>> SharedProps => _sharedProps;

    public void AddShare(Func<HttpContext, CancellationToken, Task<InertiaProps>> share)
    {
        ArgumentNullException.ThrowIfNull(share);
        _sharedProps.Add(share);
    }
}

public static class KernInertiaRegistrarExtensions
{
    public static KernPackageRegistrar ShareInertiaProps(
        this KernPackageRegistrar app,
        Func<HttpContext, CancellationToken, Task<InertiaProps>> share)
    {
        ArgumentNullException.ThrowIfNull(app);

        if (share is null)
        {
            app.AddProblem("ShareInertiaProps callback must not be null.");
            return app;
        }

        KernInertiaPackageBuilder builder = app.Builder<KernInertiaPackageBuilder>();
        builder.AddShare(share);

        if (!builder.HasInstalledCheck)
        {
            builder.HasInstalledCheck = true;
            app.OnAfterRegister(registrar =>
            {
                if (!builder.IsPackageInstalled)
                {
                    registrar.AddProblem(
                        "Shared Inertia props were registered via registrar.ShareInertiaProps(...), but KernInertiaPackage is not installed in Options.Packages.");
                }
            });
        }

        return app;
    }
}
