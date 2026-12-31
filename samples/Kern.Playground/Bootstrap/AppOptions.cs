using System.Security.Claims;
using System.Security.Cryptography;
using Kern.Admin;
using Kern.AI;
using Kern.AI.Tools;
using Kern.Auth;
using Kern.Cache;
using Kern.Core;
using Kern.Core.Authorization;
using Kern.Core.Notifications;
using Kern.Core.OpenApi;
using Kern.Core.Pagination;
using Kern.Core.Security;
using Kern.Core.UI;
using Kern.Data;
using Kern.Data.Audit;
using Kern.Data.Features;
using Kern.Data.Idempotency;
using Kern.Data.Locks;
using Kern.Data.Maintenance;
using Kern.Data.Notifications;
using Kern.Data.Outbox;
using Kern.Data.Seeding;
using Kern.Inertia;
using Kern.Jobs;
using Kern.Jobs.Audit;
using Kern.Jobs.Webhooks;
using Kern.Mail;
using Kern.Observability;
using Kern.Playground.Commands;
using Kern.Playground.Data;
using Kern.Playground.Data.Seeders;
using Kern.Playground.Handlers.Auth;
using Kern.Playground.Jobs;
using Kern.Playground.Models;
using Kern.Playground.Packages;
using Kern.Playground.Routes;
using Kern.Playground.Services;
using Kern.Playground.Verify;
using Kern.Playground.Workflows;
using Kern.RateLimiting;
using Kern.Realtime;
using Kern.Redis;
using Kern.Storage;
using Kern.Storage.Uploads;
using Kern.Verify;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Playground.Bootstrap;

public static class AppOptions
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
                    .AddPolicy(Kern.Playground.Authorization.TaskPolicies.Create, static policy => policy.RequireAssertion(static _ => true));
                services.AddKernResourcePolicy<
                    Microsoft.AspNetCore.Authorization.Infrastructure.OperationAuthorizationRequirement,
                    Kern.Playground.Authorization.TaskItemAuthorizationHandler>(
                    Kern.Playground.Authorization.TaskPolicies.Edit,
                    Kern.Playground.Authorization.TaskPolicies.EditOperation);
                services.AddKernResourcePolicy<
                    Microsoft.AspNetCore.Authorization.Infrastructure.OperationAuthorizationRequirement,
                    Kern.Playground.Authorization.TaskItemAuthorizationHandler>(
                    Kern.Playground.Authorization.TaskPolicies.Delete,
                    Kern.Playground.Authorization.TaskPolicies.DeleteOperation);
            },
        };

        options.Authorization.RequirePolicies(
            Kern.Playground.Authorization.TaskPolicies.Create,
            Kern.Playground.Authorization.TaskPolicies.Edit,
            Kern.Playground.Authorization.TaskPolicies.Delete);

        options.Packages.Add(new KernSecurityPackage(static security =>
        {
            security.ContentSecurityPolicy.DevelopmentExtraScriptSrc.Add("http://localhost:5173");
            security.ContentSecurityPolicy.DevelopmentExtraStyleSrc.Add("http://localhost:5173");
            security.ContentSecurityPolicy.DevelopmentExtraConnectSrc.Add("http://localhost:5173");
            security.ContentSecurityPolicy.DevelopmentExtraConnectSrc.Add("ws://localhost:5173");
        }));

        options.Routes.DeclareRoutes(AppRoutes.All);

        if (usePostgres)
        {
            options.Packages.Add(new KernPostgresPackage<PlaygroundDbContext>(
                postgres => postgres.ConnectionString = databaseConnectionString!));
        }

        options.Packages.Add(new KernSeedingPackage(static seeders =>
        {
            seeders.AddSeeder<PlaygroundTaskSeeder>();
        }));

        options.Packages.Add(new KernOutboxPackage(outbox =>
        {
            if (usePostgres)
            {
                outbox.PostgresConnectionString = databaseConnectionString;
            }
        }));

        options.Packages.Add(new Kern.Core.Events.KernEventsPackage(static events =>
        {
            events.Listen<Kern.Playground.Events.TaskCreatedEvent, Kern.Playground.Listeners.InvalidateTaskStatsOnCreatedListener>();
            Kern.Jobs.Events.KernJobsEventsExtensions.ListenQueued<Kern.Playground.Events.TaskCreatedEvent, AuditTaskCreatedJob>(
                events,
                static e => new AuditTaskCreatedJob(e.TaskId, e.Title));
        }));

        options.Packages.Add(new KernObservabilityPackage(static otel =>
        {
            otel.ServiceName = "kern-playground";
        }));

        options.Packages.Add(new KernCachePackage(cache =>
        {
            if (usePostgres)
            {
                cache.PostgresConnectionString = databaseConnectionString;
            }

            cache.KeyPrefix = "playground";
        }));

        options.Packages.Add(new KernLocksPackage(locks =>
        {
            if (usePostgres)
            {
                locks.PostgresConnectionString = databaseConnectionString;
            }
        }));

        options.Packages.Add(new KernFeatureFlagsPackage(features =>
        {
            if (usePostgres)
            {
                features.PostgresConnectionString = databaseConnectionString;
            }

            features.DeclareFlag(
                "tasks.beta-banner",
                description: "Shows the beta rollout badge on the Playground home page.",
                defaultEnabled: true);
            features.DeclareFlag(
                "api.experimental-status",
                description: "Enables the experimental GET /api/features/status endpoint.",
                defaultEnabled: false);
        }));

        options.Packages.Add(new Kern.Data.Permissions.KernPermissionsPackage(permissions =>
        {
            if (usePostgres)
            {
                permissions.PostgresConnectionString = databaseConnectionString;
            }

            permissions.Register(Kern.Playground.Authorization.AppPermissions.All);
            permissions.DeclareRole(
                Kern.Playground.Authorization.AppRoles.Admin,
                static role => role.GrantAllDeclared(),
                description: "Full administrative access.");
            permissions.DeclareRole(
                Kern.Playground.Authorization.AppRoles.Member,
                static role => role.Grant(
                    Kern.Playground.Authorization.AppPermissions.TasksRead,
                    Kern.Playground.Authorization.AppPermissions.TasksWrite),
                description: "Standard workspace member.");
        }));

        options.Packages.Add(new Kern.Data.Settings.KernSettingsPackage(settings =>
        {
            if (usePostgres)
            {
                settings.PostgresConnectionString = databaseConnectionString;
            }

            settings.Register(Kern.Playground.Configuration.AppSettings.All);
        }));

        options.Packages.Add(new Kern.Core.Localization.KernLocalizationPackage(static loc =>
        {
            loc.DefaultCulture = "en";
            loc.SupportedCultures.Add("de");
            loc.AddCatalog("en", new Dictionary<string, string>
            {
                ["tasks.title"] = "Tasks",
                ["tasks.count.one"] = "{0} task",
                ["tasks.count.other"] = "{0} tasks",
            });
            loc.AddCatalog("de", new Dictionary<string, string>
            {
                ["tasks.title"] = "Aufgaben",
                ["tasks.count.one"] = "{0} Aufgabe",
                ["tasks.count.other"] = "{0} Aufgaben",
            });
        }));

        options.Register = static registrar => registrar
            .ShareFeatureFlags()
            .SharePermissions()
            .SharePublicSettings()
            .ShareFlash()
            .ShareTranslations();

        options.Packages.Add(new KernIdempotencyPackage(idempotency =>
        {
            if (usePostgres)
            {
                idempotency.PostgresConnectionString = databaseConnectionString;
            }
        }));

        options.Packages.Add(new KernAuditPackage(audit =>
        {
            if (usePostgres)
            {
                audit.PostgresConnectionString = databaseConnectionString;
            }
        }));

        options.Packages.Add(new KernJobsPackage(jobs =>
        {
            if (usePostgres)
            {
                jobs.PostgresConnectionString = databaseConnectionString;
            }

            jobs.RegisterJob<AuditTaskCreatedJob, AuditTaskCreatedHandler>();
            jobs.RegisterJob<SummarizeTasksJob, SummarizeTasksHandler>(
                name: "playground.summarize-tasks",
                configure: static job =>
                {
                    job.UniqueBy<SummarizeTasksJob>(static payload => payload.Reason, KernUniqueBehavior.Merge);
                    job.WithoutOverlapping = true;
                });
            jobs.Schedule<SummarizeTasksJob>(
                name: "playground.hourly-task-summary",
                cronExpression: "0 * * * *",
                factory: static _ => new SummarizeTasksJob("scheduled"),
                timeZone: "UTC");
            jobs.ScheduleOrphanUploadCleanup(
                name: "playground.storage-orphan-cleanup",
                cronExpression: "15 * * * *",
                timeZone: "UTC");
            jobs.ScheduleAuditPrune(
                name: "playground.audit-prune",
                cronExpression: "30 2 * * *",
                timeZone: "UTC");
            jobs.RegisterWorkflow<TaskApprovalWorkflow, TaskApprovalWorkflowHandler>(name: "playground.task-approval");
            jobs.RegisterWorkflow<TaskAssistantWorkflow, TaskAssistantWorkflowHandler>(name: TaskAssistantWorkflowHandler.AgentName);
        }));

        options.Packages.Add(new KernWebhookPackage(webhooks =>
        {
            if (usePostgres)
            {
                webhooks.PostgresConnectionString = databaseConnectionString;
            }

            string? configuredWebhookSecret = Environment.GetEnvironmentVariable("WEBHOOK_SIGNING_SECRET");
            string webhookSecret = !string.IsNullOrWhiteSpace(configuredWebhookSecret)
                ? configuredWebhookSecret
                : Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

            webhooks.AddScheme("playground", scheme =>
            {
                scheme.Secret = webhookSecret;
                scheme.ReplayProtection = true;
            });
        }));

        options.Packages.Add(new KernMailPackage(static mail =>
        {
            mail.DefaultFrom = new KernMailAddress("noreply@kern.playground.local", "Kern Playground");
        }));

        options.Packages.Add(new Kern.Core.Signing.KernSigningPackage());

        // Register auth before rate limiting, realtime, and Inertia so HttpContext.User is populated before policies, hub auth, and shared props run.
        options.Packages.Add(new KernAuthPackage(auth =>
        {
            if (usePostgres)
            {
                auth.PostgresConnectionString = databaseConnectionString;
            }

            auth.ApplicationName = "Kern.Playground";
            auth.TotpIssuer = "Kern Playground";
        }));

        options.Packages.Add(new KernMaintenancePackage(maintenance =>
        {
            if (usePostgres)
            {
                maintenance.PostgresConnectionString = databaseConnectionString;
            }

            maintenance.BypassAuthorizationPolicy = "KernAdmin";
        }));

        options.Packages.Add(new KernRateLimitingPackage(rateLimiting =>
        {
            if (usePostgres)
            {
                rateLimiting.PostgresConnectionString = databaseConnectionString;
            }

            rateLimiting.AddFixedWindow("auth-login", permitLimit: 20, window: TimeSpan.FromMinutes(1), KernRateLimitPartition.ByIp);
            rateLimiting.AddFixedWindow("auth-totp", permitLimit: 10, window: TimeSpan.FromMinutes(1), KernRateLimitPartition.ByUserOrIp);
            rateLimiting.AddFixedWindow("auth-recovery", permitLimit: 5, window: TimeSpan.FromMinutes(1), KernRateLimitPartition.ByUserOrIp);
            rateLimiting.AddFixedWindow("auth-passkey", permitLimit: 10, window: TimeSpan.FromMinutes(1), KernRateLimitPartition.ByIp);
            rateLimiting.AddFixedWindow("auth-passkey-manage", permitLimit: 10, window: TimeSpan.FromMinutes(1), KernRateLimitPartition.ByUserOrIp);
            rateLimiting.AddFixedWindow("auth-email-verify", permitLimit: 20, window: TimeSpan.FromMinutes(1), KernRateLimitPartition.ByIp);
            rateLimiting.AddFixedWindow("auth-password-reset", permitLimit: 20, window: TimeSpan.FromMinutes(1), KernRateLimitPartition.ByIp);
            rateLimiting.AddFixedWindow("assistant-runs", permitLimit: 10, window: TimeSpan.FromMinutes(1), KernRateLimitPartition.ByUserOrIp);
        }));

        options.Packages.Add(new KernRealtimePackage(realtime =>
        {
            if (usePostgres)
            {
                realtime.PostgresConnectionString = databaseConnectionString;
            }

            realtime.AddPublicChannel("tasks");
            realtime.AddPublicChannel("workflows:{runId}");
            realtime.AddChannel(
                "users:{userId}",
                static (ctx, _) => ValueTask.FromResult(
                    ctx.User.Identity?.IsAuthenticated == true &&
                    string.Equals(
                        ctx.User.FindFirstValue(ClaimTypes.NameIdentifier),
                        ctx.Parameters["userId"],
                        StringComparison.Ordinal)));
        }));

        options.Packages.Add(new KernNotificationsPackage(notifications =>
        {
            if (usePostgres)
            {
                notifications.PostgresConnectionString = databaseConnectionString;
            }

            notifications.DefaultChannels =
            [
                KernNotificationDefaults.DatabaseChannel,
                KernNotificationDefaults.MailChannel,
                KernNotificationDefaults.RealtimeChannel,
            ];
        }));

        options.Packages.Add(new KernAIPackage(ai =>
        {
            if (usePostgres)
            {
                ai.PostgresConnectionString = databaseConnectionString;
            }

            ai.ChatClientFactory = static _ => new PlaygroundTaskChatClient();
            ai.RegisterAgent(TaskAssistantWorkflowHandler.AgentName, CreateTaskAssistantAgent);
        }));

        options.Packages.Add(new KernInertiaPackage(static inertia =>
        {
            inertia.DefaultTitle = "Kern Playground";
            inertia.UseVite = true;
            inertia.Vite.EntryPoint = "Resources/js/app.tsx";
            inertia.Share = static async (httpContext, cancellationToken) =>
            {
                ITaskRepository repository = httpContext.RequestServices.GetRequiredService<ITaskRepository>();
                int taskCount = await repository.CountAsync(cancellationToken);
                AuthUserSummary? currentUser = AuthHandler.GetCurrentUser(httpContext.User);
                long unreadNotifications = 0;
                if (currentUser is not null)
                {
                    INotificationStore? notificationStore = httpContext.RequestServices.GetService<INotificationStore>();
                    if (notificationStore is not null)
                    {
                        unreadNotifications = await notificationStore.GetUnreadCountAsync(currentUser.Id, cancellationToken);
                    }
                }

                return new InertiaProps
                {
                    ["appName"] = "Kern Playground",
                    ["taskCount"] = taskCount,
                    ["auth.user"] = currentUser,
                    ["auth.can"] = new AuthCapabilities(ManageAccount: currentUser is not null),
                    ["unreadNotifications"] = unreadNotifications,
                };
            };
        }));

        options.Packages.Add(new KernStoragePackage(storage =>
        {
            if (usePostgres)
            {
                storage.PostgresConnectionString = databaseConnectionString;
            }

            storage.KeyPrefix = "playground";
            storage.MaxUploadBytes = 5L * 1024 * 1024;
            string? configuredSecret = Environment.GetEnvironmentVariable("STORAGE_SIGNING_SECRET");
            storage.SigningSecret = !string.IsNullOrWhiteSpace(configuredSecret)
                ? configuredSecret
                : Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

            string? s3Bucket = Environment.GetEnvironmentVariable("STORAGE_S3_BUCKET");
            string? localPath = Environment.GetEnvironmentVariable("STORAGE_LOCAL_PATH");
            if (!string.IsNullOrWhiteSpace(s3Bucket))
            {
                storage.UseS3(s3 =>
                {
                    s3.Bucket = s3Bucket;

                    string? region = Environment.GetEnvironmentVariable("STORAGE_S3_REGION");
                    if (!string.IsNullOrWhiteSpace(region))
                    {
                        s3.Region = region;
                    }

                    string? endpoint = Environment.GetEnvironmentVariable("STORAGE_S3_ENDPOINT");
                    if (!string.IsNullOrWhiteSpace(endpoint))
                    {
                        s3.ServiceUrl = Uri.TryCreate(endpoint, UriKind.RelativeOrAbsolute, out Uri? serviceUri)
                            ? serviceUri
                            : new Uri("invalid", UriKind.Relative);
                    }

                    s3.AccessKeyId = Environment.GetEnvironmentVariable("STORAGE_S3_ACCESS_KEY");
                    s3.SecretAccessKey = Environment.GetEnvironmentVariable("STORAGE_S3_SECRET_KEY");
                    s3.ForcePathStyle = string.Equals(
                        Environment.GetEnvironmentVariable("STORAGE_S3_FORCE_PATH_STYLE"),
                        "true",
                        StringComparison.OrdinalIgnoreCase);
                });
            }
            else if (!string.IsNullOrWhiteSpace(localPath))
            {
                storage.UseLocal(localPath);
            }
            else
            {
                storage.UseInMemory();
            }
        }));

        if (!string.IsNullOrWhiteSpace(redisConnectionString))
        {
            options.Packages.Add(new KernRedisPackage(redis =>
            {
                redis.ConnectionString = redisConnectionString;
                if (!string.IsNullOrWhiteSpace(redisKeyPrefix))
                {
                    redis.KeyPrefix = redisKeyPrefix;
                }
            }));
        }

        options.Packages.Add(new InspirePackage());
        options.Packages.Add(new KernUiPackage());
        options.Packages.Add(new KernAdminPackage(static admin =>
        {
            admin.AuthorizationPolicy = "KernAdmin";
            admin.Title = "Kern Playground Admin";
        }));
        options.Packages.Add(new KernOpenApiPackage(static openApi =>
        {
            openApi.Title = "Kern Playground API";
            openApi.Version = "1.0.0";
            openApi.Description = "Reference API for Kern Playground tasks, auth, storage, notifications, and webhooks.";
        }));
        options.Packages.Add(new KernVerifyPackage(PlaygroundVerification.Configure));

        options.Commands.Add(new GenerateTypesCommand());

        options.Routes.Web = WebRoutes.Map;
        options.Routes.Api = ApiRoutes.Map;

        return options;
    }

    private static AIAgent CreateTaskAssistantAgent(IServiceProvider sp)
    {
        IServiceScopeFactory scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();
        List<AITool> tools = [.. KernFrameworkTools.CreateReadOnly(sp)];

        AITool listTasksTool = AIFunctionFactory.Create(
            async (CancellationToken cancellationToken) =>
            {
                await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
                ITaskRepository repository = scope.ServiceProvider.GetRequiredService<ITaskRepository>();
                IReadOnlyList<TaskItem> tasks = await repository.GetAllAsync(cancellationToken);
                return tasks.Select(static task => new AssistantTaskSummary(task.Id, task.Title, task.Done)).ToArray();
            },
            name: "list_tasks",
            description: "Lists current playground tasks with their ID, title, and completion status.");

        AITool completeTaskTool = new ApprovalRequiredAIFunction(
            AIFunctionFactory.Create(
                async (int taskId, CancellationToken cancellationToken) =>
                {
                    await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
                    ITaskRepository repository = scope.ServiceProvider.GetRequiredService<ITaskRepository>();
                    HybridCache cache = scope.ServiceProvider.GetRequiredService<HybridCache>();
                    IKernBroadcaster broadcaster = scope.ServiceProvider.GetRequiredService<IKernBroadcaster>();

                    IReadOnlyList<TaskItem> tasks = await repository.GetAllAsync(cancellationToken);
                    TaskItem? task = tasks.FirstOrDefault(item => item.Id == taskId);
                    if (task is null)
                    {
                        return $"Task {taskId} was not found.";
                    }

                    if (task.Done)
                    {
                        return $"Task {taskId} ('{task.Title}') is already completed.";
                    }

                    _ = await repository.ToggleAsync(taskId, cancellationToken);
                    await TaskStatsCache.InvalidateAsync(cache, cancellationToken);
                    await broadcaster.InvalidateAsync("tasks", cancellationToken);
                    return $"Completed task {taskId} ('{task.Title}').";
                },
                name: "complete_task",
                description: "Marks a playground task as completed by ID. Requires human approval."));

        tools.Add(listTasksTool);
        tools.Add(completeTaskTool);

        IChatClient chatClient = sp.GetRequiredService<IChatClient>();
        return chatClient.AsAIAgent(
            instructions: "You are the Kern Playground task assistant. Inspect framework state with read-only tools and request approval before completing tasks.",
            name: TaskAssistantWorkflowHandler.AgentName,
            tools: tools,
            services: sp);
    }
}
