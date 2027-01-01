using Kern.Core;
using Kern.Core.Authorization;
using Kern.Core.Pagination;
using Kern.Inertia;
using Kern.Playground.Authorization;
using Kern.Playground.Commands;
using Kern.Playground.Data;
using Kern.Playground.Routes;
using Kern.Playground.Services;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Playground.Bootstrap;

public static partial class AppOptions
{
    public static KernOptions Create() =>
        Create(
            Environment.GetEnvironmentVariable("DATABASE_URL"),
            Environment.GetEnvironmentVariable("REDIS_URL"),
            redisKeyPrefix: null);

    public static KernOptions Create(string? databaseConnectionString, string? redisConnectionString, string? redisKeyPrefix)
    {
        bool usePostgres = !string.IsNullOrWhiteSpace(databaseConnectionString);

        KernOptions options = new()
        {
            AppName = "Kern Playground",
            HealthPath = "/up",
            ReadinessPath = "/ready",
            ConfigureServices = services =>
            {
                // Call AddValidation in the app assembly so ValidationsGenerator emits metadata for app DTOs.
                services.AddValidation();
                services.AddKernPagination();

                if (usePostgres)
                {
                    services.AddScoped<ITaskRepository, PostgresTaskRepository>();
                    services.AddScoped<ITaskOutboxWriter, PostgresTaskOutboxWriter>();
                }
                else
                {
                    services.AddSingleton<ITaskRepository, InMemoryTaskRepository>();
                    services.AddScoped<ITaskOutboxWriter, InMemoryTaskOutboxWriter>();
                }

                services.AddSingleton<ITaskAuditLog, InMemoryTaskAuditLog>();
                services.AddSingleton<ITaskAttachmentStore, InMemoryTaskAttachmentStore>();
                services.AddSingleton<IPlaygroundUserStore, PlaygroundUserStore>();
                services.AddAuthorizationBuilder()
                    .AddPolicy("KernAdmin", static policy => policy.RequireRole("Admin"))
                    .AddPolicy(TaskPolicies.Create, static policy => policy.RequireAssertion(static _ => true));
                services.AddKernResourcePolicy<OperationAuthorizationRequirement, TaskItemAuthorizationHandler>(
                    TaskPolicies.Edit,
                    TaskPolicies.EditOperation);
                services.AddKernResourcePolicy<OperationAuthorizationRequirement, TaskItemAuthorizationHandler>(
                    TaskPolicies.Delete,
                    TaskPolicies.DeleteOperation);
            },
        };

        options.Authorization.RequirePolicies(
            TaskPolicies.Create,
            TaskPolicies.Edit,
            TaskPolicies.Delete);

        options.Routes.DeclareRoutes(AppRoutes.All);

        options.Register = static registrar => registrar
            .ShareFeatureFlags()
            .SharePermissions()
            .SharePublicSettings()
            .ShareFlash()
            .ShareTranslations();

        ConfigureDataAndPlatformPackages(
            options,
            usePostgres,
            databaseConnectionString,
            redisConnectionString,
            redisKeyPrefix);
        ConfigureWebAndUiPackages(options, usePostgres, databaseConnectionString);

        options.Commands.Add(new GenerateTypesCommand());

        options.Routes.Web = WebRoutes.Map;
        options.Routes.Api = ApiRoutes.Map;

        return options;
    }
}
