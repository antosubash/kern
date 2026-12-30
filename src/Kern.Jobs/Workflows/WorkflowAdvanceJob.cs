namespace Kern.Jobs.Workflows;

internal sealed record WorkflowAdvanceJob(Guid RunId) : IKernJob
{
    internal const string JobName = KernJobsValidator.ReservedWorkflowAdvanceJobName;
}
