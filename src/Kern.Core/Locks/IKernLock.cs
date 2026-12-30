namespace Kern.Core.Locks;

/// <summary>
/// Application-facing API for acquiring multi-node distributed locks with fencing tokens.
/// </summary>
public interface IKernLock
{
    Task<IKernLockLease?> TryAcquireAsync(
        string name,
        TimeSpan ttl,
        TimeSpan wait = default,
        CancellationToken cancellationToken = default);

    Task<IKernLockLease> AcquireAsync(
        string name,
        TimeSpan ttl,
        TimeSpan wait = default,
        CancellationToken cancellationToken = default);
}
