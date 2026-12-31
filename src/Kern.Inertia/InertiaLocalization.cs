using Kern.Core;
using Kern.Core.Localization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Inertia;

/// <summary>
/// Shares the active request's locale and merged translation catalog with Inertia pages.
/// </summary>
public static class InertiaLocalization
{
    public static KernPackageRegistrar ShareTranslations(
        this KernPackageRegistrar app,
        string propName = "i18n")
    {
        ArgumentNullException.ThrowIfNull(app);

        if (string.IsNullOrWhiteSpace(propName))
        {
            app.AddProblem("ShareTranslations propName must not be blank.");
            return app;
        }

        return app.ShareInertiaProps((httpContext, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            IKernLocalizer? localizer = httpContext.RequestServices.GetService<IKernLocalizer>();
            if (localizer is null)
            {
                return Task.FromResult(new InertiaProps());
            }

            return Task.FromResult(new InertiaProps
            {
                [propName] = new
                {
                    locale = localizer.CurrentCulture.Name,
                    supportedLocales = localizer.SupportedCultures,
                    messages = localizer.GetCatalog(),
                },
            });
        });
    }
}
