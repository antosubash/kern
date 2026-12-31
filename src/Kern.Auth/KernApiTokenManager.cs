using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Kern.Core.Audit;
using Kern.Core.Diagnostics;

namespace Kern.Auth;

public sealed class KernApiTokenManager : IKernApiTokenManager
{
    private const int _tokenSecretHexLength = 64;
    internal const int MaxUserIdLength = 256;
    internal const int MaxNameLength = 128;
    internal const int MaxScopeLength = 128;
    internal const int MaxScopeCount = 64;

    private readonly IApiTokenStore _store;
    private readonly TimeProvider _timeProvider;
    private readonly IKernAuditLog? _auditLog;

    public KernApiTokenManager(
        IApiTokenStore store,
        TimeProvider timeProvider,
        IKernAuditLog? auditLog = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _store = store;
        _timeProvider = timeProvider;
        _auditLog = auditLog;
    }

    public async Task<IssuedApiToken> CreateTokenAsync(
        string userId,
        string name,
        IEnumerable<string>? scopes = null,
        TimeSpan? lifetime = null,
        CancellationToken cancellationToken = default)
    {
        ValidateUserId(userId);
        string normalizedName = ValidateAndNormalizeName(name);
        IReadOnlyList<string> normalizedScopes = ValidateAndNormalizeScopes(scopes);

        DateTimeOffset? expiresAt = null;
        if (lifetime is not null)
        {
            if (lifetime.Value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(lifetime), "Token lifetime must be greater than zero.");
            }

            expiresAt = _timeProvider.GetUtcNow().Add(lifetime.Value);
        }

        await _store.EnsureSchemaAsync(cancellationToken);

        Guid tokenId = Guid.CreateVersion7();
        string plaintextToken = $"{KernAuthDefaults.ApiTokenPrefix}{RandomNumberGenerator.GetHexString(_tokenSecretHexLength, lowercase: true)}";
        string tokenHash = HashToken(plaintextToken);

        ApiTokenSummary summary = await _store.CreateAsync(
            tokenId,
            tokenHash,
            userId,
            normalizedName,
            normalizedScopes,
            expiresAt,
            cancellationToken);

        RecordAuthAction("token_create");
        await RecordAuditAsync(
            "auth.api_token.create",
            actorId: userId,
            resourceType: "api_token",
            resourceId: tokenId.ToString("D", CultureInfo.InvariantCulture),
            metadata: new Dictionary<string, string> { ["scopeCount"] = normalizedScopes.Count.ToString(CultureInfo.InvariantCulture) },
            cancellationToken);
        return new IssuedApiToken(summary, plaintextToken);
    }

    public Task<ApiTokenSummary?> AuthenticateAsync(
        string plaintextToken,
        CancellationToken cancellationToken = default)
    {
        if (!IsWellFormedPlaintextToken(plaintextToken))
        {
            return Task.FromResult<ApiTokenSummary?>(null);
        }

        return _store.ValidateAndTouchByHashAsync(HashToken(plaintextToken), cancellationToken);
    }

    public async Task<bool> RevokeTokenAsync(
        Guid tokenId,
        CancellationToken cancellationToken = default)
    {
        if (tokenId == Guid.Empty)
        {
            throw new ArgumentException("Token ID must not be empty.", nameof(tokenId));
        }

        await _store.EnsureSchemaAsync(cancellationToken);

        bool revoked = await _store.RevokeByIdAsync(tokenId, cancellationToken);
        if (revoked)
        {
            RecordAuthAction("token_revoke");
            await RecordAuditAsync(
                "auth.api_token.revoke",
                actorId: null,
                resourceType: "api_token",
                resourceId: tokenId.ToString("D", CultureInfo.InvariantCulture),
                metadata: null,
                cancellationToken);
        }

        return revoked;
    }

    public async Task<int> RevokeAllForUserAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        ValidateUserId(userId);

        await _store.EnsureSchemaAsync(cancellationToken);

        int count = await _store.RevokeAllForUserAsync(userId, cancellationToken);
        if (count > 0)
        {
            RecordAuthAction("token_revoke_user");
            await RecordAuditAsync(
                "auth.api_token.revoke_all",
                actorId: userId,
                resourceType: "user",
                resourceId: userId,
                metadata: new Dictionary<string, string> { ["count"] = count.ToString(CultureInfo.InvariantCulture) },
                cancellationToken);
        }

        return count;
    }

    private Task RecordAuditAsync(
        string action,
        string? actorId,
        string? resourceType,
        string? resourceId,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken cancellationToken) =>
        _auditLog is null
            ? Task.CompletedTask
            : _auditLog.RecordAsync(
                new AuditEventInput
                {
                    Action = action,
                    ActorType = string.IsNullOrEmpty(actorId) ? AuditActorType.System : AuditActorType.User,
                    Outcome = AuditOutcome.Success,
                    ActorId = actorId,
                    ResourceType = resourceType,
                    ResourceId = resourceId,
                    Metadata = metadata,
                },
                cancellationToken);

    public async Task<IReadOnlyList<ApiTokenSummary>> ListActiveTokensAsync(
        string? userId = null,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        if (userId is not null)
        {
            ValidateUserId(userId);
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        await _store.EnsureSchemaAsync(cancellationToken);
        return await _store.ListActiveAsync(userId, limit, cancellationToken);
    }

    public async Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default)
    {
        await _store.EnsureSchemaAsync(cancellationToken);
        return await _store.PruneExpiredAsync(cancellationToken);
    }

    internal static string HashToken(string plaintextToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(plaintextToken);

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        if (plaintextToken.Length <= 128)
        {
            Span<byte> utf8 = stackalloc byte[Encoding.UTF8.GetMaxByteCount(plaintextToken.Length)];
            int written = Encoding.UTF8.GetBytes(plaintextToken.AsSpan(), utf8);
            SHA256.HashData(utf8[..written], hash);
            return Convert.ToHexStringLower(hash);
        }

        SHA256.HashData(Encoding.UTF8.GetBytes(plaintextToken), hash);
        return Convert.ToHexStringLower(hash);
    }

    internal static bool IsWellFormedPlaintextToken(string? plaintextToken)
    {
        if (string.IsNullOrEmpty(plaintextToken))
        {
            return false;
        }

        if (!plaintextToken.StartsWith(KernAuthDefaults.ApiTokenPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        int expectedLength = KernAuthDefaults.ApiTokenPrefix.Length + _tokenSecretHexLength;
        if (plaintextToken.Length != expectedLength)
        {
            return false;
        }

        for (int i = KernAuthDefaults.ApiTokenPrefix.Length; i < plaintextToken.Length; i++)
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

    internal static void ValidateUserId(string userId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        if (userId.Length > MaxUserIdLength)
        {
            throw new ArgumentException($"User ID length must not exceed {MaxUserIdLength} characters.", nameof(userId));
        }
    }

    internal static string ValidateAndNormalizeName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        string trimmed = name.Trim();
        if (trimmed.Length > MaxNameLength)
        {
            throw new ArgumentException($"Token name length must not exceed {MaxNameLength} characters.", nameof(name));
        }

        if (trimmed.Any(static ch => char.IsControl(ch)))
        {
            throw new ArgumentException("Token name must not contain control characters.", nameof(name));
        }

        return trimmed;
    }

    internal static IReadOnlyList<string> ValidateAndNormalizeScopes(IEnumerable<string>? scopes)
    {
        if (scopes is null)
        {
            return [];
        }

        List<string> result = [];
        HashSet<string> seen = new(StringComparer.Ordinal);

        foreach (string scope in scopes)
        {
            if (string.IsNullOrWhiteSpace(scope)
                || scope.Length > MaxScopeLength
                || scope.Any(static ch => char.IsWhiteSpace(ch) || char.IsControl(ch)))
            {
                throw new ArgumentException(
                    $"Each token scope must be a non-empty string up to {MaxScopeLength} characters without whitespace or control characters.",
                    nameof(scopes));
            }

            if (seen.Add(scope))
            {
                result.Add(scope);
                if (result.Count > MaxScopeCount)
                {
                    throw new ArgumentException($"A token cannot declare more than {MaxScopeCount} distinct scopes.", nameof(scopes));
                }
            }
        }

        return result;
    }

    private static void RecordAuthAction(string action)
    {
        using Activity? activity = KernDiagnostics.AuthSource.StartActivity($"kern.auth.{action}");
        activity?.SetTag("kern.auth.action", action);

        TagList tags = new() { { "kern.auth.action", action } };
        KernDiagnostics.AuthEvents.Add(1, tags);
    }
}
