using Kern.Core;
using Kern.Data;
using Kern.Inertia;
using Kern.Playground.Commands;
using Kern.Playground.Data;
using Kern.Playground.Routes;
using Kern.Playground.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Playground.Bootstrap;

public static class AppOptions
{
    public static KernOptions Create()
    {
        string? databaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");
        bool usePostgres = !string.IsNullOrWhiteSpace(databaseUrl);

        KernOptions options = new()
        {
            AppName = "Kern Playground",
            HealthPath = "/up",
            ConfigureServices = services =>
            {
                // Call AddValidation in the app assembly so ValidationsGenerator emits metadata for app DTOs.
                services.AddValidation();

                if (!string.IsNullOrWhiteSpace(databaseUrl))
                {
                    services.AddKernPostgres<PlaygroundDbContext>(postgres => postgres.ConnectionString = databaseUrl);
                    services.AddScoped<ITaskRepository, PostgresTaskRepository>();
                }
                else
                {
                    services.AddSingleton<ITaskRepository, InMemoryTaskRepository>();
                }

                services.AddKernInertia(static inertia =>
                {
                    inertia.DefaultTitle = "Kern Playground";
                    inertia.UseVite = true;
                    inertia.Vite.EntryPoint = "Resources/js/app.tsx";
                    inertia.Share = static async (httpContext, cancellationToken) =>
                    {
                        ITaskRepository repository = httpContext.RequestServices.GetRequiredService<ITaskRepository>();
                        int taskCount = await repository.CountAsync(cancellationToken);
                        return new InertiaProps
                        {
                            ["appName"] = "Kern Playground",
                            ["taskCount"] = taskCount,
                        };
                    };
                });
            },
            ConfigureMiddleware = static app =>
            {
                app.UseKernInertia();
            },
        };

        options.Commands.Add(new GenerateTypesCommand());
        if (usePostgres)
        {
            options.AddKernDatabaseCommands<PlaygroundDbContext>();
        }

        options.Routes.Web = WebRoutes.Map;
        options.Routes.Api = ApiRoutes.Map;

        return options;
    }
}
