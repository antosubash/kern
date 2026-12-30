namespace Kern.Jobs;

public sealed class KernJobOptions
{
    private static readonly TimeSpan[] _defaultBackoff =
    [
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(60),
    ];

    public string Queue { get; set; } = "default";

    public int MaxAttempts { get; set; } = 3;

    public IReadOnlyList<TimeSpan> Backoff { get; set; } = _defaultBackoff;

    public TimeSpan? Timeout { get; set; }
}
