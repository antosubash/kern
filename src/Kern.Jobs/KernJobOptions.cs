namespace Kern.Jobs;

public enum KernUniqueBehavior
{
    Reject = 0,
    Merge = 1,
}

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

    /// <summary>
    /// When true, rejects or merges duplicate enqueues while an identical job (same type and payload,
    /// or same <see cref="UniqueBy{TJob}"/> key) is pending or running.
    /// </summary>
    public bool Unique { get; set; }

    /// <summary>
    /// Controls whether a conflicting unique job dispatch is rejected (<see cref="KernUniqueBehavior.Reject"/>)
    /// or merged to return the existing active job ID (<see cref="KernUniqueBehavior.Merge"/>).
    /// </summary>
    public KernUniqueBehavior UniqueBehavior { get; set; } = KernUniqueBehavior.Reject;

    /// <summary>
    /// When true, ensures at most one instance of this job (or per <see cref="OverlapBy{TJob}"/> key)
    /// executes at a time across all worker nodes using <see cref="Kern.Core.Locks.IKernLock"/>.
    /// </summary>
    public bool WithoutOverlapping { get; set; }

    /// <summary>
    /// Optional cluster-wide concurrency limit for this job (or per <see cref="OverlapBy{TJob}"/> key),
    /// enforced via <see cref="Kern.Core.Locks.IKernLock"/> slots.
    /// </summary>
    public int? MaxConcurrent { get; set; }

    /// <summary>
    /// Distributed lock lease duration held while executing an overlap-guarded job.
    /// </summary>
    public TimeSpan OverlapLockTtl { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Delay before rescheduling a job when its overlap/concurrency lock cannot be acquired.
    /// </summary>
    public TimeSpan OverlapReleaseDelay { get; set; } = TimeSpan.FromSeconds(5);

    internal Func<object, string>? UniqueKeySelector { get; private set; }

    internal Func<object, string>? OverlapKeySelector { get; private set; }

    public KernJobOptions UniqueBy<TJob>(
        Func<TJob, string> keySelector,
        KernUniqueBehavior onConflict = KernUniqueBehavior.Reject)
        where TJob : IKernJob
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        Unique = true;
        UniqueBehavior = onConflict;
        UniqueKeySelector = job => keySelector((TJob)job);
        return this;
    }

    public KernJobOptions OverlapBy<TJob>(Func<TJob, string> keySelector)
        where TJob : IKernJob
    {
        ArgumentNullException.ThrowIfNull(keySelector);
        WithoutOverlapping = true;
        OverlapKeySelector = job => keySelector((TJob)job);
        return this;
    }
}
