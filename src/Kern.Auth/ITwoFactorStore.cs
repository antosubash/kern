namespace Kern.Auth;

public interface ITwoFactorStore
{
    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    Task UpsertPendingTotpAsync(
        string userId,
        string protectedSecret,
        CancellationToken cancellationToken = default);

    Task<TotpRecord?> GetTotpAsync(
        string userId,
        CancellationToken cancellationToken = default);

    Task<bool> EnableTotpAsync(
        string userId,
        long initialTimeStep,
        IReadOnlyList<string> recoveryCodeHashes,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically records <paramref name="timeStep"/> only when it is strictly greater than the
    /// persisted <c>last_used_time_step</c>, preventing TOTP replay across concurrent nodes.
    /// </summary>
    Task<bool> TryRecordTotpTimeStepAsync(
        string userId,
        long timeStep,
        CancellationToken cancellationToken = default);

    Task<bool> ReplaceRecoveryCodesAsync(
        string userId,
        IReadOnlyList<string> recoveryCodeHashes,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically consumes a matching unconsumed recovery code hash for <paramref name="userId"/>.
    /// </summary>
    Task<bool> ConsumeRecoveryCodeAsync(
        string userId,
        string codeHash,
        CancellationToken cancellationToken = default);

    Task<int> CountRemainingRecoveryCodesAsync(
        string userId,
        CancellationToken cancellationToken = default);

    Task<bool> DisableTotpAsync(
        string userId,
        CancellationToken cancellationToken = default);
}
