namespace Kern.Auth;

/// <summary>
/// Pluggable backing store for multi-node Personal Access / API Tokens.
/// Implementations store only SHA-256 hashes of tokens and never persist plaintext secrets.
/// </summary>
public interface IApiTokenStore
{
    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    Task<ApiTokenSummary> CreateAsync(
        Guid tokenId,
        string tokenHash,
        string userId,
        string name,
        IReadOnlyList<string> scopes,
        DateTimeOffset? expiresAt,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates that a token matching <paramref name="tokenHash"/> is active (not revoked and not expired)
    /// and atomically updates its <c>last_used_at</c> timestamp.
    /// </summary>
    Task<ApiTokenSummary?> ValidateAndTouchByHashAsync(
        string tokenHash,
        CancellationToken cancellationToken = default);

    Task<bool> RevokeByIdAsync(
        Guid tokenId,
        CancellationToken cancellationToken = default);

    Task<int> RevokeAllForUserAsync(
        string userId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ApiTokenSummary>> ListActiveAsync(
        string? userId = null,
        int limit = 50,
        CancellationToken cancellationToken = default);

    Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default);
}
