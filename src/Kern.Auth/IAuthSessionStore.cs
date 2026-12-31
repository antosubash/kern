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

    async Task<IReadOnlyList<Guid>> RevokeOtherForUserAsync(
        string userId,
        Guid exceptSessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        if (exceptSessionId == Guid.Empty)
        {
            return await RevokeAllForUserAsync(userId, cancellationToken);
        }

        IReadOnlyList<AuthSessionSummary> active = await ListActiveAsync(userId, limit: 500, cancellationToken);
        List<Guid> revoked = [];
        foreach (AuthSessionSummary session in active)
        {
            if (session.SessionId == exceptSessionId)
            {
                continue;
            }

            if (await RevokeByIdAsync(session.SessionId, cancellationToken))
            {
                revoked.Add(session.SessionId);
            }
        }

        return revoked;
    }

    Task<IReadOnlyList<AuthSessionSummary>> ListActiveAsync(
        string? userId = null,
        int limit = 50,
        CancellationToken cancellationToken = default);

    Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default);
}
