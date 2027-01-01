using System.Security.Claims;
using System.Security.Cryptography;
using Kern.Auth;
using Kern.Cache;
using Kern.Core;
using Kern.Core.Events;
using Kern.Core.Localization;
using Kern.Core.Notifications;
using Kern.Core.Security;
using Kern.Core.Signing;
using Kern.Data;
using Kern.Data.Audit;
using Kern.Data.Features;
using Kern.Data.Idempotency;
using Kern.Data.Locks;
using Kern.Data.Maintenance;
using Kern.Data.Notifications;
using Kern.Data.Outbox;
using Kern.Data.Permissions;
using Kern.Data.Seeding;
using Kern.Data.Settings;
using Kern.Jobs;
using Kern.Jobs.Audit;
using Kern.Jobs.Events;
using Kern.Jobs.Webhooks;
using Kern.Mail;
using Kern.Observability;
using Kern.Playground.Authorization;
using Kern.Playground.Configuration;
using Kern.Playground.Data;
using Kern.Playground.Data.Seeders;
using Kern.Playground.Events;
using Kern.Playground.Jobs;
using Kern.Playground.Listeners;
using Kern.Playground.Workflows;
using Kern.RateLimiting;
using Kern.Realtime;
using Kern.Redis;
using Kern.Storage;
using Kern.Storage.Uploads;

namespace Kern.Playground.Bootstrap;

public static partial class AppOptions
{
    private static void ConfigureDataAndPlatformPackages(
        KernOptions options,
        bool usePostgres,
        string? databaseConnectionString,
        string? redisConnectionString,
        string? redisKeyPrefix)
    {
        options.Packages.Add(new KernSecurityPackage(static security =>
        {
            security.ContentSecurityPolicy.DevelopmentExtraScriptSrc.Add("http://localhost:5173");
            security.ContentSecurityPolicy.DevelopmentExtraStyleSrc.Add("http://localhost:5173");
            security.ContentSecurityPolicy.DevelopmentExtraConnectSrc.Add("http://localhost:5173");
            security.ContentSecurityPolicy.DevelopmentExtraConnectSrc.Add("ws://localhost:5173");
        }));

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

        options.Packages.Add(new KernEventsPackage(static events =>
        {
            events.Listen<TaskCreatedEvent, InvalidateTaskStatsOnCreatedListener>();
            KernJobsEventsExtensions.ListenQueued<TaskCreatedEvent, AuditTaskCreatedJob>(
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

        options.Packages.Add(new KernPermissionsPackage(permissions =>
        {
            if (usePostgres)
            {
                permissions.PostgresConnectionString = databaseConnectionString;
            }

            permissions.Register(AppPermissions.All);
            permissions.DeclareRole(
                AppRoles.Admin,
                static role => role.GrantAllDeclared(),
                description: "Full administrative access.");
            permissions.DeclareRole(
                AppRoles.Member,
                static role => role.Grant(
                    AppPermissions.TasksRead,
                    AppPermissions.TasksWrite),
                description: "Standard workspace member.");
        }));

        options.Packages.Add(new KernSettingsPackage(settings =>
        {
            if (usePostgres)
            {
                settings.PostgresConnectionString = databaseConnectionString;
            }

            settings.Register(AppSettings.All);
        }));

        options.Packages.Add(new KernLocalizationPackage(static loc =>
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

        options.Packages.Add(new KernSigningPackage());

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

        ConfigureStorageAndRedisPackages(options, usePostgres, databaseConnectionString, redisConnectionString, redisKeyPrefix);
    }

    private static void ConfigureStorageAndRedisPackages(
        KernOptions options,
        bool usePostgres,
        string? databaseConnectionString,
        string? redisConnectionString,
        string? redisKeyPrefix)
    {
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
    }
}
