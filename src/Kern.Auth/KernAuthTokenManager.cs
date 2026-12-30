using System.Diagnostics;
using System.Security.Cryptography;
using Kern.Core.Diagnostics;

namespace Kern.Auth;

public sealed class KernAuthTokenManager : IKernAuthTokenManager
{
    private const int _tokenSecretHexLength = 64;
    private const string _invalidOrExpiredReason = "Invalid or expired token.";

    private readonly IAuthTokenStore _store;
    private readonly IKernSessionManager _sessionManager;
    private readonly KernAuthOptions _options;
    private readonly TimeProvider _timeProvider;

    public KernAuthTokenManager(
        IAuthTokenStore store,
        IKernSessionManager sessionManager,
        KernAuthOptions options,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(sessionManager);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _store = store;
        _sessionManager = sessionManager;
        _options = options;
        _timeProvider = timeProvider;
    }

    public Task<IssuedAuthToken> IssueEmailVerificationTokenAsync(
        string userId,
        TimeSpan? lifetime = null,
        CancellationToken cancellationToken = default) =>
        IssueTokenAsync(
            userId,
            AuthTokenPurposes.EmailVerify,
            KernAuthDefaults.EmailVerifyTokenPrefix,
            lifetime ?? _options.EmailVerificationTokenLifetime,
            "email_verify_issued",
            cancellationToken);

    public async Task<AuthTokenConsumeResult> ConsumeEmailVerificationTokenAsync(
        string plaintextToken,
        CancellationToken cancellationToken = default)
    {
        if (!IsWellFormedPlaintextToken(plaintextToken, KernAuthDefaults.EmailVerifyTokenPrefix))
        {
            RecordAuthAction("email_verify_failed");
            return AuthTokenConsumeResult.Failed(_invalidOrExpiredReason);
        }

        await _store.EnsureSchemaAsync(cancellationToken);

        string tokenHash = KernApiTokenManager.HashToken(plaintextToken);
        AuthTokenRecord? consumed = await _store.ConsumeByHashAsync(
            tokenHash,
            AuthTokenPurposes.EmailVerify,
            cancellationToken);

        if (consumed is null)
        {
            RecordAuthAction("email_verify_failed");
            return AuthTokenConsumeResult.Failed(_invalidOrExpiredReason);
        }

        _ = await _store.RevokeActiveForUserAsync(
            consumed.UserId,
            AuthTokenPurposes.EmailVerify,
            cancellationToken);

        RecordAuthAction("email_verify_consumed");
        return AuthTokenConsumeResult.Success(consumed.TokenId, consumed.UserId);
    }

    public Task<IssuedAuthToken> IssuePasswordResetTokenAsync(
        string userId,
        TimeSpan? lifetime = null,
        CancellationToken cancellationToken = default) =>
        IssueTokenAsync(
            userId,
            AuthTokenPurposes.PasswordReset,
            KernAuthDefaults.PasswordResetTokenPrefix,
            lifetime ?? _options.PasswordResetTokenLifetime,
            "password_reset_issued",
            cancellationToken);

    public async Task<AuthTokenConsumeResult> CompletePasswordResetAsync(
        string plaintextToken,
        Func<string, CancellationToken, Task> updatePasswordAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updatePasswordAsync);

        if (!IsWellFormedPlaintextToken(plaintextToken, KernAuthDefaults.PasswordResetTokenPrefix))
        {
            RecordAuthAction("password_reset_failed");
            return AuthTokenConsumeResult.Failed(_invalidOrExpiredReason);
        }

        await _store.EnsureSchemaAsync(cancellationToken);

        string tokenHash = KernApiTokenManager.HashToken(plaintextToken);
        AuthTokenRecord? consumed = await _store.ConsumeByHashAsync(
            tokenHash,
            AuthTokenPurposes.PasswordReset,
            cancellationToken);

        if (consumed is null)
        {
            RecordAuthAction("password_reset_failed");
            return AuthTokenConsumeResult.Failed(_invalidOrExpiredReason);
        }

        await updatePasswordAsync(consumed.UserId, cancellationToken);

        // Invalidate any concurrently issued reset tokens and end every session + SignalR socket (Rule 15).
        _ = await _store.RevokeActiveForUserAsync(
            consumed.UserId,
            AuthTokenPurposes.PasswordReset,
            cancellationToken);

        _ = await _sessionManager.RevokeAllForUserAsync(consumed.UserId, cancellationToken);

        RecordAuthAction("password_reset_completed");
        return AuthTokenConsumeResult.Success(consumed.TokenId, consumed.UserId);
    }

    internal static void ValidatePurpose(string purpose)
    {
        if (!AuthTokenPurposes.IsValid(purpose))
        {
            // Never echo the raw purpose value in case a caller passed a secret token by mistake (Rule 14).
            throw new ArgumentException(
                $"Unsupported auth token purpose. Expected '{AuthTokenPurposes.EmailVerify}' or '{AuthTokenPurposes.PasswordReset}'.",
                nameof(purpose));
        }
    }

    internal static bool IsWellFormedPlaintextToken(string? plaintextToken, string expectedPrefix)
    {
        if (string.IsNullOrEmpty(plaintextToken))
        {
            return false;
        }

        if (!plaintextToken.StartsWith(expectedPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        int expectedLength = expectedPrefix.Length + _tokenSecretHexLength;
        if (plaintextToken.Length != expectedLength)
        {
            return false;
        }

        for (int i = expectedPrefix.Length; i < plaintextToken.Length; i++)
        {
            char ch = plaintextToken[i];
            bool isLowerHex = (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f');
            if (!isLowerHex)
            {
                return false;
            }
        }

        return true;
    }

    private async Task<IssuedAuthToken> IssueTokenAsync(
        string userId,
        string purpose,
        string prefix,
        TimeSpan lifetime,
        string diagnosticAction,
        CancellationToken cancellationToken)
    {
        KernApiTokenManager.ValidateUserId(userId);
        ValidatePurpose(purpose);

        if (lifetime <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(lifetime),
                "Token lifetime must be greater than zero.");
        }

        await _store.EnsureSchemaAsync(cancellationToken);

        // Invalidate older active tokens for the same user and purpose so only the latest link works.
        _ = await _store.RevokeActiveForUserAsync(userId, purpose, cancellationToken);

        Guid tokenId = Guid.CreateVersion7();
        string plaintextToken = $"{prefix}{RandomNumberGenerator.GetHexString(_tokenSecretHexLength, lowercase: true)}";
        string tokenHash = KernApiTokenManager.HashToken(plaintextToken);
        DateTimeOffset expiresAt = _timeProvider.GetUtcNow().Add(lifetime);

        AuthTokenRecord record = await _store.CreateAsync(
            tokenId,
            tokenHash,
            userId,
            purpose,
            expiresAt,
            cancellationToken);

        RecordAuthAction(diagnosticAction);
        return new IssuedAuthToken(record, plaintextToken);
    }

    private static void RecordAuthAction(string action)
    {
        using Activity? activity = KernDiagnostics.AuthSource.StartActivity($"kern.auth.{action}");
        activity?.SetTag("kern.auth.action", action);

        TagList tags = new() { { "kern.auth.action", action } };
        KernDiagnostics.AuthEvents.Add(1, tags);
    }
}
