namespace Kern.Auth.Stores;

public sealed class InMemoryTwoFactorStore : ITwoFactorStore
{
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, TotpRecord> _totp = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<RecoveryCodeEntry>> _recoveryCodes = new(StringComparer.Ordinal);

    public InMemoryTwoFactorStore(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task UpsertPendingTotpAsync(
        string userId,
        string protectedSecret,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(protectedSecret);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_totp.TryGetValue(userId, out TotpRecord? existing) && existing.IsEnabled)
            {
                throw new InvalidOperationException("Cannot overwrite an enabled TOTP factor.");
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            _totp[userId] = new TotpRecord(
                userId,
                protectedSecret,
                IsEnabled: false,
                LastUsedTimeStep: null,
                CreatedAt: existing?.CreatedAt ?? now,
                ConfirmedAt: null,
                UpdatedAt: now);
        }

        return Task.CompletedTask;
    }

    public Task<TotpRecord?> GetTotpAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            _totp.TryGetValue(userId, out TotpRecord? record);
            return Task.FromResult(record);
        }
    }

    public Task<bool> EnableTotpAsync(
        string userId,
        long initialTimeStep,
        IReadOnlyList<string> recoveryCodeHashes,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        ArgumentNullException.ThrowIfNull(recoveryCodeHashes);
        ValidateCodeHashes(recoveryCodeHashes);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_totp.TryGetValue(userId, out TotpRecord? existing) || existing.IsEnabled)
            {
                return Task.FromResult(false);
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            _totp[userId] = existing with
            {
                IsEnabled = true,
                LastUsedTimeStep = initialTimeStep,
                ConfirmedAt = now,
                UpdatedAt = now,
            };

            _recoveryCodes[userId] = recoveryCodeHashes
                .Select(hash => new RecoveryCodeEntry(hash, ConsumedAt: null))
                .ToList();

            return Task.FromResult(true);
        }
    }

    public Task<bool> TryRecordTotpTimeStepAsync(
        string userId,
        long timeStep,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_totp.TryGetValue(userId, out TotpRecord? existing) || !existing.IsEnabled)
            {
                return Task.FromResult(false);
            }

            if (existing.LastUsedTimeStep.HasValue && existing.LastUsedTimeStep.Value >= timeStep)
            {
                return Task.FromResult(false);
            }

            _totp[userId] = existing with
            {
                LastUsedTimeStep = timeStep,
                UpdatedAt = _timeProvider.GetUtcNow(),
            };

            return Task.FromResult(true);
        }
    }

    public Task<bool> ReplaceRecoveryCodesAsync(
        string userId,
        IReadOnlyList<string> recoveryCodeHashes,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        ArgumentNullException.ThrowIfNull(recoveryCodeHashes);
        ValidateCodeHashes(recoveryCodeHashes);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_totp.TryGetValue(userId, out TotpRecord? existing) || !existing.IsEnabled)
            {
                return Task.FromResult(false);
            }

            _recoveryCodes[userId] = recoveryCodeHashes
                .Select(hash => new RecoveryCodeEntry(hash, ConsumedAt: null))
                .ToList();

            return Task.FromResult(true);
        }
    }

    public Task<bool> ConsumeRecoveryCodeAsync(
        string userId,
        string codeHash,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        ArgumentException.ThrowIfNullOrWhiteSpace(codeHash);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_recoveryCodes.TryGetValue(userId, out List<RecoveryCodeEntry>? entries))
            {
                return Task.FromResult(false);
            }

            for (int i = 0; i < entries.Count; i++)
            {
                RecoveryCodeEntry entry = entries[i];
                if (entry.ConsumedAt is null && string.Equals(entry.CodeHash, codeHash, StringComparison.Ordinal))
                {
                    entries[i] = entry with { ConsumedAt = _timeProvider.GetUtcNow() };
                    return Task.FromResult(true);
                }
            }

            return Task.FromResult(false);
        }
    }

    public Task<int> CountRemainingRecoveryCodesAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_recoveryCodes.TryGetValue(userId, out List<RecoveryCodeEntry>? entries))
            {
                return Task.FromResult(0);
            }

            int count = entries.Count(static entry => entry.ConsumedAt is null);
            return Task.FromResult(count);
        }
    }

    public Task<bool> DisableTotpAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        KernApiTokenManager.ValidateUserId(userId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            bool removed = _totp.Remove(userId);
            _ = _recoveryCodes.Remove(userId);
            return Task.FromResult(removed);
        }
    }

    private static void ValidateCodeHashes(IReadOnlyList<string> hashes)
    {
        if (hashes.Count == 0)
        {
            throw new ArgumentException("At least one recovery code hash is required.", nameof(hashes));
        }

        foreach (string hash in hashes)
        {
            if (string.IsNullOrWhiteSpace(hash))
            {
                throw new ArgumentException("Recovery code hash must not be blank.", nameof(hashes));
            }
        }
    }

    private sealed record RecoveryCodeEntry(string CodeHash, DateTimeOffset? ConsumedAt);
}
