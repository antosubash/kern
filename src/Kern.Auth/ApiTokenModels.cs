namespace Kern.Auth;

/// <summary>
/// Safe, non-secret metadata for a Personal Access / API Token.
/// Never contains the plaintext token or its SHA-256 hash (Rule 14).
/// </summary>
public sealed record ApiTokenSummary(
    Guid TokenId,
    string UserId,
    string Name,
    IReadOnlyList<string> Scopes,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? RevokedAt);

/// <summary>
/// Returned once when a new API token is created. Callers should display or transmit
/// <see cref="PlaintextToken"/> once and never persist or log it.
/// </summary>
public sealed record IssuedApiToken(
    ApiTokenSummary Token,
    string PlaintextToken);
