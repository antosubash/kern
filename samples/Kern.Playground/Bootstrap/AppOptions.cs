using Kern.Core;
using Kern.Inertia;
using Kern.Playground.Routes;
using Kern.Playground.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Playground.Bootstrap;

public static class AppOptions
{
    public static KernOptions Create()
    {
        KernOptions options = new()
        {
            AppName = "Kern Playground",
            HealthPath = "/up",
            ConfigureServices = static services =>
            {
                // Call AddValidation in the app assembly so ValidationsGenerator emits metadata for app DTOs.
                services.AddValidation();
                services.AddSingleton<PlaygroundTaskStore>();
                services.AddKernInertia(static inertia =>
                {
                    inertia.DefaultTitle = "Kern Playground";
                    inertia.UseVite = true;
                    inertia.Vite.EntryPoint = "Resources/js/app.tsx";
                    inertia.Share = static (httpContext, _) =>
                    {
                        PlaygroundTaskStore store = httpContext.RequestServices.GetRequiredService<PlaygroundTaskStore>();
                        return Task.FromResult(
                            new InertiaProps
                            {
                                ["appName"] = "Kern Playground",
                                ["taskCount"] = store.Count,
                            });
                    };
                });
            },
            ConfigureMiddleware = static app =>
            {
                app.UseKernInertia();
            },
        };

        options.Routes.Web = WebRoutes.Map;
        options.Routes.Api = ApiRoutes.Map;

        return options;
    }
}
