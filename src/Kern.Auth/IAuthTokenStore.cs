namespace Kern.Auth;

/// <summary>
/// Pluggable backing store for single-use, time-bounded email verification and password reset tokens.
/// Implementations store only SHA-256 hashes of tokens and never persist plaintext secrets (Rule 14).
/// </summary>
public interface IAuthTokenStore
{
    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    Task<AuthTokenRecord> CreateAsync(
        Guid tokenId,
        string tokenHash,
        string userId,
        string purpose,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically marks an unconsumed, unexpired token matching <paramref name="tokenHash"/>
    /// and <paramref name="purpose"/> as consumed and returns its non-secret metadata,
    /// or <c>null</c> if missing, expired, already consumed, or scoped to another purpose.
    /// </summary>
    Task<AuthTokenRecord?> ConsumeByHashAsync(
        string tokenHash,
        string purpose,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Invalidates all unconsumed, unexpired tokens for <paramref name="userId"/>
    /// and <paramref name="purpose"/>, returning the number of invalidated tokens.
    /// </summary>
    Task<int> RevokeActiveForUserAsync(
        string userId,
        string purpose,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes all consumed or expired tokens and returns the number of pruned rows.
    /// </summary>
    Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default);
}
