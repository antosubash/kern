namespace Kern.Auth;

/// <summary>
/// Coordinates creation, validation, listing, and cross-node revocation of Personal Access / API Tokens.
/// </summary>
public interface IKernApiTokenManager
{
    Task<IssuedApiToken> CreateTokenAsync(
        string userId,
        string name,
        IEnumerable<string>? scopes = null,
        TimeSpan? lifetime = null,
        CancellationToken cancellationToken = default);

    Task<ApiTokenSummary?> AuthenticateAsync(
        string plaintextToken,
        CancellationToken cancellationToken = default);

    Task<bool> RevokeTokenAsync(
        Guid tokenId,
        CancellationToken cancellationToken = default);

    Task<int> RevokeAllForUserAsync(
        string userId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ApiTokenSummary>> ListActiveTokensAsync(
        string? userId = null,
        int limit = 50,
        CancellationToken cancellationToken = default);

    Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default);
}
