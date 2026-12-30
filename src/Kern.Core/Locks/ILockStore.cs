namespace Kern.Core.Locks;

/// <summary>
/// Backing storage contract for multi-node distributed locks with monotonically increasing
/// fencing tokens evaluated against an authoritative shared clock.
/// </summary>
public interface ILockStore
{
    string DriverName { get; }

    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    Task<LockAcquireResult> TryAcquireAsync(
        string name,
        Guid ownerToken,
        TimeSpan ttl,
        CancellationToken cancellationToken = default);

    Task<LockAcquireResult> RenewAsync(
        string name,
        Guid ownerToken,
        long fencingToken,
        TimeSpan ttl,
        CancellationToken cancellationToken = default);

    Task<bool> ReleaseAsync(
        string name,
        Guid ownerToken,
        long fencingToken,
        CancellationToken cancellationToken = default);

    Task<bool> ForceReleaseAsync(string name, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LockSummary>> ListActiveAsync(int limit = 50, CancellationToken cancellationToken = default);
}
