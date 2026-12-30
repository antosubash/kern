namespace Kern.Auth;

public interface IAuthSessionStore
{
    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    Task CreateAsync(
        Guid sessionId,
        string sessionKeyHash,
        string userId,
        byte[] ticketBytes,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default);

    Task<AuthSessionRecord?> GetActiveByKeyHashAsync(
        string sessionKeyHash,
        CancellationToken cancellationToken = default);

    Task<bool> RenewByKeyHashAsync(
        string sessionKeyHash,
        byte[] ticketBytes,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default);

    Task<Guid?> RevokeByKeyHashAsync(
        string sessionKeyHash,
        CancellationToken cancellationToken = default);

    Task<bool> RevokeByIdAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Guid>> RevokeAllForUserAsync(
        string userId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AuthSessionSummary>> ListActiveAsync(
        string? userId = null,
        int limit = 50,
        CancellationToken cancellationToken = default);

    Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default);
}
