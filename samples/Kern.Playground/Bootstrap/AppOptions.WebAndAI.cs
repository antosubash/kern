using Kern.Admin;
using Kern.AI;
using Kern.AI.Tools;
using Kern.Core;
using Kern.Core.Notifications;
using Kern.Core.OpenApi;
using Kern.Core.UI;
using Kern.Inertia;
using Kern.Playground.Data;
using Kern.Playground.Handlers.Auth;
using Kern.Playground.Models;
using Kern.Playground.Packages;
using Kern.Playground.Services;
using Kern.Playground.Verify;
using Kern.Playground.Workflows;
using Kern.Realtime;
using Kern.Verify;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Playground.Bootstrap;

public static partial class AppOptions
{
    private static void ConfigureWebAndUiPackages(
        KernOptions options,
        bool usePostgres,
        string? databaseConnectionString)
    {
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

        options.Packages.Add(new InspirePackage());
        options.Packages.Add(new KernUiPackage(new KernBrand
        {
            Name = "Kern Playground",
        }));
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
