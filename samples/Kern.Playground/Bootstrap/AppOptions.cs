using Kern.AI;
using Kern.AI.Tools;
using Kern.Core;
using Kern.Data;
using Kern.Inertia;
using Kern.Jobs;
using Kern.Playground.Commands;
using Kern.Playground.Data;
using Kern.Playground.Jobs;
using Kern.Playground.Models;
using Kern.Playground.Routes;
using Kern.Playground.Services;
using Kern.Playground.Workflows;
using Kern.Realtime;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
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

                services.AddSingleton<ITaskAuditLog, InMemoryTaskAuditLog>();

                services.AddKernJobs(jobs =>
                {
                    if (!string.IsNullOrWhiteSpace(databaseUrl))
                    {
                        jobs.PostgresConnectionString = databaseUrl;
                    }

                    jobs.RegisterJob<AuditTaskCreatedJob, AuditTaskCreatedHandler>();
                    jobs.RegisterWorkflow<TaskApprovalWorkflow, TaskApprovalWorkflowHandler>(name: "playground.task-approval");
                    jobs.RegisterWorkflow<TaskAssistantWorkflow, TaskAssistantWorkflowHandler>(name: TaskAssistantWorkflowHandler.AgentName);
                });

                services.AddKernRealtime(realtime =>
                {
                    if (!string.IsNullOrWhiteSpace(databaseUrl))
                    {
                        realtime.PostgresConnectionString = databaseUrl;
                    }

                    realtime.AddPublicChannel("tasks");
                    realtime.AddPublicChannel("workflows:{runId}");
                });

                services.AddKernAI(ai =>
                {
                    if (!string.IsNullOrWhiteSpace(databaseUrl))
                    {
                        ai.PostgresConnectionString = databaseUrl;
                    }

                    ai.ChatClientFactory = static _ => new PlaygroundTaskChatClient();
                    ai.RegisterAgent(TaskAssistantWorkflowHandler.AgentName, CreateTaskAssistantAgent);
                });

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
                app.MapKernRealtime();
            },
        };

        options.Commands.Add(new GenerateTypesCommand());
        options.AddKernJobCommands();
        options.AddKernWorkflowCommands();
        options.AddKernAICommands();
        if (usePostgres)
        {
            options.AddKernDatabaseCommands<PlaygroundDbContext>();
        }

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
