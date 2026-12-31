using Kern.Core;
using Kern.Core.UI;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Inertia;

/// <summary>
/// Shares consumed one-time <see cref="KernFlashMessage"/> items with Inertia pages.
/// </summary>
public static class InertiaFlash
{
    /// <summary>
    /// Consumes the current request's one-time flash messages via <see cref="IKernFlash"/>
    /// and returns them for serialization to Inertia pages.
    /// </summary>
    public static IReadOnlyList<KernFlashMessage> Consume(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        IKernFlash? flash = httpContext.RequestServices.GetService<IKernFlash>();
        return flash is null ? [] : flash.Consume();
    }

    /// <summary>
    /// Shares consumed one-time flash messages with every Inertia page under <paramref name="propName"/>.
    /// </summary>
    public static KernPackageRegistrar ShareFlash(
        this KernPackageRegistrar app,
        string propName = "flash")
    {
        ArgumentNullException.ThrowIfNull(app);

        if (string.IsNullOrWhiteSpace(propName))
        {
            app.AddProblem("ShareFlash propName must not be blank.");
            return app;
        }

        return app.ShareInertiaProps((httpContext, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<KernFlashMessage> messages = Consume(httpContext);
            return Task.FromResult(new InertiaProps
            {
                [propName] = messages,
            });
        });
    }
}
