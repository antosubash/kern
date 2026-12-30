namespace Kern.Auth;

/// <summary>
/// Coordinates issuance, atomic single-use consumption, and revocation side effects
/// for email verification and password reset tokens across all nodes.
/// </summary>
public interface IKernAuthTokenManager
{
    Task<IssuedAuthToken> IssueEmailVerificationTokenAsync(
        string userId,
        TimeSpan? lifetime = null,
        CancellationToken cancellationToken = default);

    Task<AuthTokenConsumeResult> ConsumeEmailVerificationTokenAsync(
        string plaintextToken,
        CancellationToken cancellationToken = default);

    Task<IssuedAuthToken> IssuePasswordResetTokenAsync(
        string userId,
        TimeSpan? lifetime = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically consumes a password reset token, invokes <paramref name="updatePasswordAsync"/>
    /// with the resolved user ID, invalidates remaining active password reset tokens for that user,
    /// and revokes all active sessions and live SignalR connections across every node (Rule 15).
    /// </summary>
    Task<AuthTokenConsumeResult> CompletePasswordResetAsync(
        string plaintextToken,
        Func<string, CancellationToken, Task> updatePasswordAsync,
        CancellationToken cancellationToken = default);
}
