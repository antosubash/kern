using Microsoft.AspNetCore.Identity;

namespace Kern.Auth.Stores;

public sealed class InMemoryPasskeyStore : IPasskeyStore
{
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _passkeys = new(StringComparer.Ordinal);

    public InMemoryPasskeyStore(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task AddOrUpdateAsync(
        string userId,
        UserPasskeyInfo passkey,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        ArgumentNullException.ThrowIfNull(passkey);
        KernPasskeyManager.ValidateCredentialId(passkey.CredentialId);
        cancellationToken.ThrowIfCancellationRequested();

        string key = ToKey(passkey.CredentialId);
        lock (_gate)
        {
            if (_passkeys.TryGetValue(key, out Entry? existing)
                && !string.Equals(existing.UserId, userId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("A passkey with the same credential ID is already registered to another user.");
            }

            _passkeys[key] = new Entry(userId, Clone(passkey), existing?.LastUsedAt);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<UserPasskeyInfo>> GetByUserIdAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            List<UserPasskeyInfo> results =
            [
                .. _passkeys.Values
                    .Where(entry => string.Equals(entry.UserId, userId, StringComparison.Ordinal))
                    .OrderByDescending(static entry => entry.Info.CreatedAt)
                    .Select(static entry => Clone(entry.Info))
            ];

            return Task.FromResult<IReadOnlyList<UserPasskeyInfo>>(results);
        }
    }

    public Task<StoredPasskey?> FindByCredentialIdAsync(
        byte[] credentialId,
        CancellationToken cancellationToken = default)
    {
        KernPasskeyManager.ValidateCredentialId(credentialId);
        cancellationToken.ThrowIfCancellationRequested();

        string key = ToKey(credentialId);
        lock (_gate)
        {
            return _passkeys.TryGetValue(key, out Entry? entry)
                ? Task.FromResult<StoredPasskey?>(new StoredPasskey(entry.UserId, Clone(entry.Info), entry.LastUsedAt))
                : Task.FromResult<StoredPasskey?>(null);
        }
    }

    public Task<UserPasskeyInfo?> FindAsync(
        string userId,
        byte[] credentialId,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        KernPasskeyManager.ValidateCredentialId(credentialId);
        cancellationToken.ThrowIfCancellationRequested();

        string key = ToKey(credentialId);
        lock (_gate)
        {
            if (_passkeys.TryGetValue(key, out Entry? entry)
                && string.Equals(entry.UserId, userId, StringComparison.Ordinal))
            {
                return Task.FromResult<UserPasskeyInfo?>(Clone(entry.Info));
            }

            return Task.FromResult<UserPasskeyInfo?>(null);
        }
    }

    public Task<IReadOnlyList<PasskeySummary>> ListSummariesAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            List<PasskeySummary> results =
            [
                .. _passkeys.Values
                    .Where(entry => string.Equals(entry.UserId, userId, StringComparison.Ordinal))
                    .OrderByDescending(static entry => entry.Info.CreatedAt)
                    .Select(static entry => KernPasskeyManager.ToSummary(entry.Info, entry.LastUsedAt))
            ];

            return Task.FromResult<IReadOnlyList<PasskeySummary>>(results);
        }
    }

    public Task<bool> TryUpdateSignCountAsync(
        string userId,
        byte[] credentialId,
        uint newSignCount,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        KernPasskeyManager.ValidateCredentialId(credentialId);
        cancellationToken.ThrowIfCancellationRequested();

        string key = ToKey(credentialId);
        lock (_gate)
        {
            if (!_passkeys.TryGetValue(key, out Entry? entry)
                || !string.Equals(entry.UserId, userId, StringComparison.Ordinal))
            {
                return Task.FromResult(false);
            }

            uint current = entry.Info.SignCount;
            if ((current > 0 || newSignCount > 0) && newSignCount <= current)
            {
                return Task.FromResult(false);
            }

            UserPasskeyInfo updated = Clone(entry.Info);
            updated.SignCount = newSignCount;
            _passkeys[key] = entry with
            {
                Info = updated,
                LastUsedAt = _timeProvider.GetUtcNow(),
            };

            return Task.FromResult(true);
        }
    }

    public Task<bool> RemoveAsync(
        string userId,
        byte[] credentialId,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        KernPasskeyManager.ValidateCredentialId(credentialId);
        cancellationToken.ThrowIfCancellationRequested();

        string key = ToKey(credentialId);
        lock (_gate)
        {
            if (!_passkeys.TryGetValue(key, out Entry? entry)
                || !string.Equals(entry.UserId, userId, StringComparison.Ordinal))
            {
                return Task.FromResult(false);
            }

            return Task.FromResult(_passkeys.Remove(key));
        }
    }

    private static string ToKey(byte[] credentialId) => Convert.ToHexStringLower(credentialId);

    private static UserPasskeyInfo Clone(UserPasskeyInfo info)
    {
        UserPasskeyInfo copy = new(
            [.. info.CredentialId],
            [.. info.PublicKey],
            info.CreatedAt,
            info.SignCount,
            info.Transports is null ? [] : [.. info.Transports],
            info.IsUserVerified,
            info.IsBackupEligible,
            info.IsBackedUp,
            [.. info.AttestationObject],
            [.. info.ClientDataJson])
        {
            Name = info.Name,
            Aaguid = info.Aaguid is null ? null : [.. info.Aaguid],
        };
        return copy;
    }

    private sealed record Entry(string UserId, UserPasskeyInfo Info, DateTimeOffset? LastUsedAt);
}
