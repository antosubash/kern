namespace Kern.Jobs.Workflows;

public sealed class KernWorkflowOptions
{
    public string Queue { get; set; } = "default";

    public int MaxAttempts { get; set; } = 3;

    public TimeSpan Lease { get; set; } = TimeSpan.FromSeconds(60);

    public IReadOnlyList<TimeSpan> Backoff { get; set; } =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(2),
    ];
}

public sealed record KernWorkflowRegistration(
    string Name,
    Type WorkflowType,
    Type HandlerType,
    KernWorkflowOptions Options);
