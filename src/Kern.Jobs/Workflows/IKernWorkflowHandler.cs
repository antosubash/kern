namespace Kern.Jobs.Workflows;

public interface IKernWorkflowHandler<in TWorkflow>
    where TWorkflow : IKernWorkflow
{
    Task ExecuteAsync(WorkflowRun run, TWorkflow workflow, CancellationToken cancellationToken);
}
