namespace Kern.Auth;

public sealed record AuthSessionSummary(
    Guid SessionId,
    string UserId,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastSeenAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? RevokedAt);

#pragma warning disable CA1819 // Store implementations defensively clone TicketBytes; byte[] avoids an extra copy for TicketSerializer.Deserialize(byte[]).
public sealed record AuthSessionRecord(
    Guid SessionId,
    string UserId,
    byte[] TicketBytes,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastSeenAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? RevokedAt);
#pragma warning restore CA1819
