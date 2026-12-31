using Kern.Core.Locks;

namespace Kern.Jobs.Worker;

/// <summary>
/// Per-scope execution metadata populated by <see cref="KernQueueWorker"/> for the currently running job.
/// </summary>
public sealed class KernJobExecutionContext
{
    private readonly Lock _leaseGate = new();
    private IKernLockLease? _activeOverlapLease;
    private TimeSpan _activeOverlapLockTtl;

    public long JobId { get; internal set; }

    public int Attempt { get; internal set; } = 1;

    public int MaxAttempts { get; internal set; } = 1;

    public bool IsFinalAttempt => Attempt >= MaxAttempts;

    public TimeSpan? OverlapDeferredDelay { get; set; }

    internal void SetActiveOverlapLease(IKernLockLease lease, TimeSpan ttl)
    {
        lock (_leaseGate)
        {
            _activeOverlapLease = lease;
            _activeOverlapLockTtl = ttl;
        }
    }

    internal void ClearActiveOverlapLease()
    {
        lock (_leaseGate)
        {
            _activeOverlapLease = null;
            _activeOverlapLockTtl = TimeSpan.Zero;
        }
    }

    internal async Task<bool> RenewActiveOverlapLeaseAsync(CancellationToken cancellationToken)
    {
        IKernLockLease? lease;
        TimeSpan ttl;
        lock (_leaseGate)
        {
            lease = _activeOverlapLease;
            ttl = _activeOverlapLockTtl;
        }

        return lease is null || await lease.RenewAsync(ttl, cancellationToken);
    }
}
