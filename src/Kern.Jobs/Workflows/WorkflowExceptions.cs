namespace Kern.Jobs.Workflows;

public sealed class WorkflowReplayException : Exception
{
    public WorkflowReplayException()
    {
    }

    public WorkflowReplayException(string message)
        : base(message)
    {
    }

    public WorkflowReplayException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public WorkflowReplayException(
        Guid runId,
        int sequence,
        string expectedStepKey,
        string actualStepKey,
        string expectedStepKind,
        string actualStepKind)
        : base(
            $"Workflow replay mismatch at sequence {sequence} for run {runId}: " +
            $"expected ({expectedStepKind}, '{expectedStepKey}') but got ({actualStepKind}, '{actualStepKey}').")
    {
        RunId = runId;
        Sequence = sequence;
        ExpectedStepKey = expectedStepKey;
        ActualStepKey = actualStepKey;
        ExpectedStepKind = expectedStepKind;
        ActualStepKind = actualStepKind;
    }

    public Guid RunId { get; }

    public int Sequence { get; }

    public string ExpectedStepKey { get; } = string.Empty;

    public string ActualStepKey { get; } = string.Empty;

    public string ExpectedStepKind { get; } = string.Empty;

    public string ActualStepKind { get; } = string.Empty;
}

public sealed class WorkflowTokenTimeoutException : Exception
{
    public WorkflowTokenTimeoutException()
    {
    }

    public WorkflowTokenTimeoutException(string message)
        : base(message)
    {
    }

    public WorkflowTokenTimeoutException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public WorkflowTokenTimeoutException(string stepKey, string tokenId)
        : base($"Workflow wait step '{stepKey}' timed out before token '{tokenId}' was resolved.")
    {
        StepKey = stepKey;
        TokenId = tokenId;
    }

    public string StepKey { get; } = string.Empty;

    public string TokenId { get; } = string.Empty;
}

#pragma warning disable CA1032, CA1064 // Internal control-flow signals used only between WorkflowRun and WorkflowAdvanceJobHandler.
internal sealed class WorkflowSuspendedException : Exception
{
    public WorkflowSuspendedException(DateTimeOffset? wakeAt, string? dedupKey, TimeSpan? delay)
        : base("Workflow execution suspended awaiting wake-up or external token.")
    {
        WakeAt = wakeAt;
        DedupKey = dedupKey;
        Delay = delay;
    }

    public DateTimeOffset? WakeAt { get; }

    public string? DedupKey { get; }

    public TimeSpan? Delay { get; }
}

internal sealed class WorkflowLeaseLostException : Exception
{
    public WorkflowLeaseLostException(Guid runId)
        : base($"Workflow run {runId} lease is no longer held by this worker.")
    {
        RunId = runId;
    }

    public Guid RunId { get; }
}
#pragma warning restore CA1032, CA1064
