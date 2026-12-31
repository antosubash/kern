namespace Kern.Jobs;

public sealed class KernDispatchOptions
{
    public string? Queue { get; set; }

    public TimeSpan? Delay { get; set; }

    public string? DeduplicationKey { get; set; }

    public KernUniqueBehavior? UniqueBehavior { get; set; }
}
