namespace Kern.Core.Locks;

/// <summary>
/// Represents an acquired distributed lock lease carrying a strictly monotonically increasing
/// fencing token. Disposing the lease performs a best-effort, idempotent release.
/// </summary>
public interface IKernLockLease : IAsyncDisposable
{
    string Name { get; }

    long FencingToken { get; }

    Guid OwnerToken { get; }

    DateTimeOffset ExpiresAt { get; }

    Task<bool> RenewAsync(TimeSpan ttl, CancellationToken cancellationToken = default);

    Task<bool> ReleaseAsync(CancellationToken cancellationToken = default);
}
