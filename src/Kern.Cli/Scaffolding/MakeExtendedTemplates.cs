namespace Kern.Cli.Scaffolding;

internal static class MakeExtendedTemplates
{
    public static (IReadOnlyDictionary<string, string> Files, string Snippet) BuildFactory(
        string name,
        string rootNamespace)
    {
        string modelType = $"{name}Model";
        string factoryType = $"{name}Factory";

        string factoryCode = $$"""
            using Kern.Testing.Factories;

            namespace {{rootNamespace}}.Tests.Factories;

            /// <summary>
            /// Replace with your domain model or EF Core entity when wiring <see cref="{{factoryType}}"/>.
            /// </summary>
            public sealed record {{modelType}}(
                int Id,
                string Name,
                bool IsActive,
                DateTimeOffset CreatedAt);

            /// <summary>
            /// Immutable, isolated test data factory for <see cref="{{modelType}}"/>.
            /// </summary>
            public sealed class {{factoryType}} : KernFactory<{{modelType}}>
            {
                public {{factoryType}}(TimeProvider? timeProvider = null)
                    : base(timeProvider)
                {
                }

                protected override {{modelType}} Define(KernFactoryContext context) =>
                    new(
                        Id: context.Sequence,
                        Name: $"{{name}} #{context.Sequence}",
                        IsActive: true,
                        CreatedAt: context.UtcNow);

                public {{factoryType}} Inactive() =>
                    (this.State(static item => item with { IsActive = false }) as {{factoryType}})
                    ?? throw new InvalidOperationException("State clone must preserve factory type.");
            }

            """;

        string snippet = $$"""
            // In your test class (isolated per test, zero static state):
            {{factoryType}} factory = new(timeProvider);
            {{modelType}} single = factory.Make();
            IReadOnlyList<{{modelType}}> batch = factory.MakeMany(3);
            """;

        Dictionary<string, string> files = new(StringComparer.Ordinal)
        {
            [$"Tests/Factories/{factoryType}.cs"] = factoryCode,
        };

        return (files, snippet);
    }

    public static (IReadOnlyDictionary<string, string> Files, string Snippet) BuildPolicy(
        string name,
        string slug,
        string rootNamespace)
    {
        string resourceType = $"{name}Resource";
        string policiesType = $"{name}Policies";
        string handlerType = $"{name}AuthorizationHandler";

        string policyCode = $$"""
            using System.Security.Claims;
            using Microsoft.AspNetCore.Authorization;
            using Microsoft.AspNetCore.Authorization.Infrastructure;

            namespace {{rootNamespace}}.Authorization;

            /// <summary>
            /// Replace with your domain resource type when wiring <see cref="{{handlerType}}"/>.
            /// </summary>
            public sealed record {{resourceType}}(string Id, string? OwnerId);

            /// <summary>
            /// Policy names and operations for <see cref="{{resourceType}}"/>.
            /// </summary>
            public static class {{policiesType}}
            {
                public const string Edit = "{{slug}}.edit";
                public const string Delete = "{{slug}}.delete";

                public static readonly OperationAuthorizationRequirement EditOperation = new() { Name = Edit };
                public static readonly OperationAuthorizationRequirement DeleteOperation = new() { Name = Delete };
            }

            /// <summary>
            /// Fail-closed resource authorization handler for <see cref="{{resourceType}}"/>.
            /// </summary>
            public sealed class {{handlerType}}
                : AuthorizationHandler<OperationAuthorizationRequirement, {{resourceType}}>
            {
                protected override Task HandleRequirementAsync(
                    AuthorizationHandlerContext context,
                    OperationAuthorizationRequirement requirement,
                    {{resourceType}} resource)
                {
                    ArgumentNullException.ThrowIfNull(context);
                    ArgumentNullException.ThrowIfNull(requirement);
                    ArgumentNullException.ThrowIfNull(resource);

                    if (context.User.Identity?.IsAuthenticated != true)
                    {
                        return Task.CompletedTask;
                    }

                    if (context.User.IsInRole("Admin"))
                    {
                        context.Succeed(requirement);
                        return Task.CompletedTask;
                    }

                    string? userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
                    if (!string.IsNullOrWhiteSpace(userId) &&
                        string.Equals(userId, resource.OwnerId, StringComparison.Ordinal))
                    {
                        context.Succeed(requirement);
                    }

                    return Task.CompletedTask;
                }
            }

            """;

        string snippet = $$"""
            // In Bootstrap/AppOptions.cs inside ConfigureServices:
            services.AddKernResourcePolicy<OperationAuthorizationRequirement, {{handlerType}}>(
                {{policiesType}}.Edit,
                {{policiesType}}.EditOperation);
            services.AddKernResourcePolicy<OperationAuthorizationRequirement, {{handlerType}}>(
                {{policiesType}}.Delete,
                {{policiesType}}.DeleteOperation);

            // And register startup policy verification:
            options.Authorization.RequirePolicies({{policiesType}}.Edit, {{policiesType}}.Delete);
            """;

        Dictionary<string, string> files = new(StringComparer.Ordinal)
        {
            [$"Authorization/{handlerType}.cs"] = policyCode,
        };

        return (files, snippet);
    }

    public static (IReadOnlyDictionary<string, string> Files, string Snippet) BuildNotification(
        string name,
        string slug,
        string rootNamespace)
    {
        string notificationType = $"{name}Notification";

        string notificationCode = $$"""
            using Kern.Core.Notifications;

            namespace {{rootNamespace}}.Notifications;

            /// <summary>
            /// Multi-channel notification dispatched via <see cref="IKernNotifier"/>.
            /// </summary>
            public sealed record {{notificationType}}(
                string Subject,
                string Message,
                string? ActionHref = null) : INotification
            {
                public string NotificationType => "app.{{slug}}";

                public IReadOnlyList<string> Channels =>
                [
                    KernNotificationDefaults.DatabaseChannel,
                    KernNotificationDefaults.MailChannel,
                    KernNotificationDefaults.RealtimeChannel,
                ];

                public DatabaseNotificationContent BuildDatabaseNotification(NotificationRecipient recipient) =>
                    new(
                        Title: Subject,
                        Body: Message,
                        Href: ActionHref);

                public EmailNotificationContent BuildEmail(NotificationRecipient recipient) =>
                    new(
                        Subject: Subject,
                        Heading: Subject,
                        Body: Message,
                        ActionLabel: ActionHref is null ? null : "View details",
                        ActionHref: ActionHref);

                public RealtimeNotificationContent BuildRealtimeEvent(NotificationRecipient recipient) =>
                    new(
                        EventName: "notifications.{{slug}}",
                        Title: Subject,
                        Href: ActionHref);
            }

            """;

        string snippet = $$"""
            // Dispatch from any handler or service using IKernNotifier:
            await notifier.SendAsync(
                new NotificationRecipient(userId, email: userEmail),
                new {{notificationType}}("Update", "Your action completed."),
                cancellationToken);
            """;

        Dictionary<string, string> files = new(StringComparer.Ordinal)
        {
            [$"Notifications/{notificationType}.cs"] = notificationCode,
        };

        return (files, snippet);
    }

    public static (IReadOnlyDictionary<string, string> Files, string Snippet) BuildJobMiddleware(
        string name,
        string rootNamespace)
    {
        string middlewareType = $"{name}JobMiddleware";

        string middlewareCode = $$"""
            using Kern.Jobs;
            using Microsoft.Extensions.Logging;

            namespace {{rootNamespace}}.Jobs.Middleware;

            /// <summary>
            /// Composable job execution middleware running inside each job's DI scope.
            /// </summary>
            public sealed partial class {{middlewareType}} : IKernJobMiddleware
            {
                private readonly ILogger<{{middlewareType}}> _logger;

                public {{middlewareType}}(ILogger<{{middlewareType}}> logger)
                {
                    ArgumentNullException.ThrowIfNull(logger);
                    _logger = logger;
                }

                public async Task InvokeAsync(KernJobMiddlewareContext context, Func<Task> next)
                {
                    ArgumentNullException.ThrowIfNull(context);
                    ArgumentNullException.ThrowIfNull(next);

                    LogJobStarting(_logger, context.JobType, context.Attempt);
                    await next();
                    LogJobCompleted(_logger, context.JobType, context.Attempt);
                }

                [LoggerMessage(Level = LogLevel.Debug, Message = "Starting job {JobType} (attempt {Attempt}).")]
                private static partial void LogJobStarting(ILogger logger, string jobType, int attempt);

                [LoggerMessage(Level = LogLevel.Debug, Message = "Completed job {JobType} (attempt {Attempt}).")]
                private static partial void LogJobCompleted(ILogger logger, string jobType, int attempt);
            }

            """;

        string snippet = $$"""
            // In Bootstrap/AppOptions.cs inside KernJobsPackage:
            jobs.UseMiddleware<{{middlewareType}}>();
            """;

        Dictionary<string, string> files = new(StringComparer.Ordinal)
        {
            [$"Jobs/Middleware/{middlewareType}.cs"] = middlewareCode,
        };

        return (files, snippet);
    }
}
