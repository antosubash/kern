namespace Kern.Jobs.Workflows;

public interface IKernWorkflowEngine
{
    Task<WorkflowStartResult> StartAsync<TWorkflow>(
        TWorkflow workflow,
        WorkflowStartOptions? options = null,
        CancellationToken cancellationToken = default)
        where TWorkflow : IKernWorkflow;

    Task<WorkflowTokenResolveResult> ResolveTokenAsync<TPayload>(
        string tokenId,
        TPayload payload,
        CancellationToken cancellationToken = default);

    Task<bool> CancelAsync(Guid runId, CancellationToken cancellationToken = default);

    Task<WorkflowRunDetails?> GetDetailsAsync(Guid runId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WorkflowRunSummary>> ListRunsAsync(
        WorkflowStatus? status = null,
        int limit = 20,
        CancellationToken cancellationToken = default);
}
