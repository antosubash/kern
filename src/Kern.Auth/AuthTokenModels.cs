namespace Kern.Auth;

/// <summary>
/// Supported purposes for single-use authentication tokens stored in <c>kern_auth_tokens</c>.
/// </summary>
public static class AuthTokenPurposes
{
    public const string EmailVerify = "email_verify";
    public const string PasswordReset = "password_reset";

    public static bool IsValid(string? purpose) =>
        string.Equals(purpose, EmailVerify, StringComparison.Ordinal)
        || string.Equals(purpose, PasswordReset, StringComparison.Ordinal);
}

/// <summary>
/// Safe, non-secret metadata for a single-use authentication token.
/// Never contains the plaintext token or its SHA-256 hash (Rule 14).
/// </summary>
public sealed record AuthTokenRecord(
    Guid TokenId,
    string UserId,
    string Purpose,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? ConsumedAt);

/// <summary>
/// Returned once when a single-use authentication token is issued.
/// Callers must deliver <see cref="PlaintextToken"/> only over a private channel
/// (such as email) and never persist, log, or trace it (Rule 14).
/// </summary>
public sealed record IssuedAuthToken(
    AuthTokenRecord Token,
    string PlaintextToken)
{
    public override string ToString() =>
        $"IssuedAuthToken {{ Token = {Token}, PlaintextToken = [REDACTED] }}";
}

/// <summary>
/// Outcome of attempting to consume a single-use authentication token.
/// Failure reasons are constant and non-enumerating.
/// </summary>
public sealed record AuthTokenConsumeResult(
    bool Succeeded,
    string? UserId = null,
    Guid? TokenId = null,
    string? FailureReason = null)
{
    public static AuthTokenConsumeResult Success(Guid tokenId, string userId) =>
        new(Succeeded: true, UserId: userId, TokenId: tokenId, FailureReason: null);

    public static AuthTokenConsumeResult Failed(string failureReason) =>
        new(Succeeded: false, UserId: null, TokenId: null, FailureReason: failureReason);
}
