namespace Kern.Auth;

public interface IPasskeyChallengeStore
{
    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    Task CreateAsync(
        Guid challengeId,
        string challengeHash,
        string purpose,
        string? userId,
        string stateJson,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically consumes an unconsumed, unexpired passkey challenge matching
    /// <paramref name="challengeHash"/>, <paramref name="purpose"/>, and (when stored)
    /// <paramref name="expectedUserId"/>.
    /// </summary>
    Task<PasskeyChallengeRecord?> ConsumeAsync(
        string challengeHash,
        string purpose,
        string? expectedUserId,
        CancellationToken cancellationToken = default);

    Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default);
}
