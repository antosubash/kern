using Kern.AI;
using Kern.AI.Workflows;
using Kern.Jobs.Workflows;

namespace Kern.Playground.Workflows;

public sealed class TaskAssistantWorkflowHandler : IKernWorkflowHandler<TaskAssistantWorkflow>
{
    public const string AgentName = "playground.task-assistant";

    private readonly IServiceProvider _services;

    public TaskAssistantWorkflowHandler(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
    }

    public async Task ExecuteAsync(
        WorkflowRun run,
        TaskAssistantWorkflow workflow,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(workflow);

        _ = await run.RunAgentAsync(
            _services,
            AgentName,
            workflow.Prompt,
            new KernAgentRunOptions
            {
                StreamChannel = $"workflows:{run.RunId}",
                ApprovalTimeout = TimeSpan.FromHours(24),
            },
            cancellationToken);
    }
}
