using Kern.AI.Tools;
using Kern.Inertia;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Kern.Playground.Workflows;
using Kern.Realtime;
using Microsoft.AspNetCore.Http;

namespace Kern.Playground.Handlers.Assistant;

public static class AssistantHandler
{
    public static async Task<IResult> Show(
        ITaskRepository repository,
        KernRealtimeOptions realtimeOptions,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(realtimeOptions);

        IReadOnlyList<TaskItem> tasks = await repository.GetAllAsync(cancellationToken);
        List<AssistantToolSummary> builtInTools =
        [
            .. KernFrameworkTools.DescribeBuiltInTools()
                .Select(static tool => new AssistantToolSummary(tool.Name, tool.Subsystem, tool.Description)),
        ];
        List<AssistantTaskSummary> taskSummaries =
        [
            .. tasks.Select(static task => new AssistantTaskSummary(task.Id, task.Title, task.Done)),
        ];

        return Kern.Inertia.Inertia.Render(
            "Assistant",
            new InertiaProps
            {
                ["appName"] = "Kern Playground",
                ["taskCount"] = tasks.Count,
                ["agentName"] = TaskAssistantWorkflowHandler.AgentName,
                ["realtimeHubPath"] = realtimeOptions.HubPath,
                ["builtInTools"] = builtInTools,
                ["tasks"] = Kern.Inertia.Inertia.Always(taskSummaries).Live("tasks"),
            });
    }
}
