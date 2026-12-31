using Microsoft.AspNetCore.Identity;

namespace Kern.Auth;

public interface IPasskeyStore
{
    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    Task AddOrUpdateAsync(
        string userId,
        UserPasskeyInfo passkey,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UserPasskeyInfo>> GetByUserIdAsync(
        string userId,
        CancellationToken cancellationToken = default);

    Task<StoredPasskey?> FindByCredentialIdAsync(
        byte[] credentialId,
        CancellationToken cancellationToken = default);

    Task<UserPasskeyInfo?> FindAsync(
        string userId,
        byte[] credentialId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PasskeySummary>> ListSummariesAsync(
        string userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically updates the authenticator sign count and <c>last_used_at</c>.
    /// Rejects regressions when either the stored or incoming sign count is non-zero
    /// (<c>newSignCount &gt; storedSignCount</c>), preventing cloned-authenticator replays across nodes.
    /// </summary>
    Task<bool> TryUpdateSignCountAsync(
        string userId,
        byte[] credentialId,
        uint newSignCount,
        CancellationToken cancellationToken = default);

    Task<bool> RemoveAsync(
        string userId,
        byte[] credentialId,
        CancellationToken cancellationToken = default);
}
