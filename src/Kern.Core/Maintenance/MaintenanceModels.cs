using System.Security.Cryptography;
using System.Text;

namespace Kern.Core.Maintenance;

/// <summary>
/// Cluster-wide maintenance mode state persisted in PostgreSQL, Redis, or in-memory storage.
/// Stores only a SHA-256 hash of any bypass secret, never plaintext (Rule 14).
/// </summary>
public sealed record MaintenanceState(
    bool IsEnabled,
    int RetryAfterSeconds,
    string? Message,
    string? BypassSecretHash,
    bool PauseQueueWorkers,
    DateTimeOffset UpdatedAt)
{
    public static MaintenanceState Disabled(DateTimeOffset updatedAt) =>
        new(
            IsEnabled: false,
            RetryAfterSeconds: KernMaintenanceValidation.DefaultRetryAfterSeconds,
            Message: null,
            BypassSecretHash: null,
            PauseQueueWorkers: false,
            UpdatedAt: updatedAt);
}

/// <summary>
/// Request payload for enabling cluster-wide maintenance mode via <see cref="IKernMaintenanceService"/>.
/// </summary>
public sealed record MaintenanceEnableRequest(
    int RetryAfterSeconds = KernMaintenanceValidation.DefaultRetryAfterSeconds,
    string? Message = null,
    string? BypassSecret = null,
    bool PauseQueueWorkers = false);

/// <summary>
/// Configuration options for cluster-wide maintenance mode middleware and stores.
/// </summary>
public sealed class KernMaintenanceOptions
{
    public const string DefaultBypassCookieName = "__Kern.MaintenanceBypass";
    public const string DefaultBypassHeaderName = "X-Kern-Maintenance-Bypass";
    public const string DefaultMessageText = "We are currently performing scheduled maintenance. Please check back shortly.";

    /// <summary>
    /// Local node cache duration for reading maintenance state. Defaults to 5 seconds so
    /// inactive requests incur zero database/Redis round-trips. Set to <see cref="TimeSpan.Zero"/> to bypass local caching.
    /// </summary>
    public TimeSpan CacheTtl { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Name of the Data Protection–encrypted cookie issued when a valid bypass secret is presented.
    /// </summary>
    public string BypassCookieName { get; set; } = DefaultBypassCookieName;

    /// <summary>
    /// Request header inspected for a maintenance bypass secret.
    /// </summary>
    public string BypassHeaderName { get; set; } = DefaultBypassHeaderName;

    /// <summary>
    /// Optional ASP.NET Core authorization policy name whose satisfied users bypass maintenance mode (for example, <c>"KernAdmin"</c>).
    /// </summary>
    public string? BypassAuthorizationPolicy { get; set; }

    /// <summary>
    /// Additional request path prefixes that remain reachable during maintenance mode.
    /// </summary>
    public IList<string> ExcludedPaths { get; } = [];

    /// <summary>
    /// Liveness probe path that always bypasses maintenance mode. Defaults to <c>/up</c>.
    /// </summary>
    public string? HealthPath { get; set; } = "/up";

    /// <summary>
    /// Readiness probe path that always bypasses maintenance mode. Defaults to <c>/ready</c>.
    /// </summary>
    public string? ReadinessPath { get; set; } = "/ready";

    /// <summary>
    /// API path prefix used to decide whether to emit RFC 7807 JSON instead of HTML. Defaults to <c>/api</c>.
    /// </summary>
    public string ApiPrefix { get; set; } = "/api";

    /// <summary>
    /// Fallback message displayed on the 503 response when no custom message was supplied to <c>app:down</c>.
    /// </summary>
    public string DefaultMessage { get; set; } = DefaultMessageText;

    /// <summary>
    /// Default <c>Retry-After</c> value in seconds when not specified on <c>app:down</c>.
    /// </summary>
    public int DefaultRetryAfterSeconds { get; set; } = KernMaintenanceValidation.DefaultRetryAfterSeconds;

    /// <summary>
    /// Optional PostgreSQL connection string for <c>PostgresMaintenanceStore</c>.
    /// When omitted, <c>InMemoryMaintenanceStore</c> is used for local dev/tests.
    /// </summary>
    public string? PostgresConnectionString { get; set; }
}

/// <summary>
/// Strict input and configuration validation plus constant-time bypass secret verification
/// for maintenance mode (Rules 11 &amp; 14).
/// </summary>
public static class KernMaintenanceValidation
{
    public const int DefaultRetryAfterSeconds = 60;
    public const int MinRetryAfterSeconds = 1;
    public const int MaxRetryAfterSeconds = 86_400;
    public const int MaxMessageLength = 500;
    public const int MinBypassSecretLength = 16;
    public const int MaxBypassSecretLength = 256;
    public const int MaxHeaderOrCookieNameLength = 128;
    public const int MaxPathLength = 256;
    public static readonly TimeSpan MaxCacheTtl = TimeSpan.FromMinutes(5);

    public static void ValidateOptions(KernMaintenanceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.CacheTtl < TimeSpan.Zero || options.CacheTtl > MaxCacheTtl)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                $"Maintenance CacheTtl must be between 0 seconds and {MaxCacheTtl.TotalMinutes:0} minutes.");
        }

        ValidateTokenName(options.BypassCookieName, nameof(options.BypassCookieName));
        ValidateTokenName(options.BypassHeaderName, nameof(options.BypassHeaderName));
        ValidateRetryAfter(options.DefaultRetryAfterSeconds, nameof(options.DefaultRetryAfterSeconds));

        if (string.IsNullOrWhiteSpace(options.DefaultMessage))
        {
            throw new ArgumentException("Maintenance DefaultMessage cannot be blank.", nameof(options));
        }

        ValidateMessage(options.DefaultMessage, nameof(options.DefaultMessage));

        if (options.BypassAuthorizationPolicy is not null && string.IsNullOrWhiteSpace(options.BypassAuthorizationPolicy))
        {
            throw new ArgumentException("Maintenance BypassAuthorizationPolicy cannot be whitespace.", nameof(options));
        }

        ValidateOptionalPath(options.HealthPath, nameof(options.HealthPath));
        ValidateOptionalPath(options.ReadinessPath, nameof(options.ReadinessPath));
        ValidateRequiredPath(options.ApiPrefix, nameof(options.ApiPrefix));

        for (int i = 0; i < options.ExcludedPaths.Count; i++)
        {
            ValidateRequiredPath(options.ExcludedPaths[i], $"{nameof(options.ExcludedPaths)}[{i}]");
        }
    }

    public static void ValidateRetryAfter(int retryAfterSeconds, string paramName = "retryAfterSeconds")
    {
        if (retryAfterSeconds < MinRetryAfterSeconds || retryAfterSeconds > MaxRetryAfterSeconds)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                $"RetryAfterSeconds must be between {MinRetryAfterSeconds} and {MaxRetryAfterSeconds}.");
        }
    }

    public static string? NormalizeAndValidateMessage(string? message, string paramName = "message")
    {
        if (message is null)
        {
            return null;
        }

        string trimmed = message.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        ValidateMessage(trimmed, paramName);
        return trimmed;
    }

    public static void ValidateBypassSecret(string secret, string paramName = "bypassSecret")
    {
        ArgumentNullException.ThrowIfNull(secret);

        if (secret.Length < MinBypassSecretLength || secret.Length > MaxBypassSecretLength)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                $"Maintenance bypass secret must be between {MinBypassSecretLength} and {MaxBypassSecretLength} characters.");
        }

        foreach (char c in secret)
        {
            if (char.IsControl(c))
            {
                throw new ArgumentException("Maintenance bypass secret cannot contain control characters.", paramName);
            }
        }
    }

    public static void ValidateSecretHash(string? secretHash, string paramName = "bypassSecretHash")
    {
        if (secretHash is null)
        {
            return;
        }

        if (secretHash.Length != 64)
        {
            throw new ArgumentException("Bypass secret hash must be a 64-character lowercase hex SHA-256 digest.", paramName);
        }

        foreach (char c in secretHash)
        {
            bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
            if (!isHex)
            {
                throw new ArgumentException("Bypass secret hash must be lowercase hexadecimal.", paramName);
            }
        }
    }

    public static string ComputeSecretHash(string secret)
    {
        ValidateBypassSecret(secret);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexStringLower(hash);
    }

    public static bool VerifySecret(string candidateSecret, string storedSecretHash)
    {
        if (string.IsNullOrEmpty(candidateSecret)
            || candidateSecret.Length > MaxBypassSecretLength
            || string.IsNullOrEmpty(storedSecretHash)
            || storedSecretHash.Length != 64)
        {
            return false;
        }

        string candidateHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(candidateSecret)));
        return ConstantTimeEqualsAscii(candidateHash, storedSecretHash);
    }

    public static bool ConstantTimeEqualsAscii(string left, string right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        Span<byte> leftBytes = left.Length <= 256 ? stackalloc byte[left.Length] : new byte[left.Length];
        Span<byte> rightBytes = right.Length <= 256 ? stackalloc byte[right.Length] : new byte[right.Length];
        Encoding.UTF8.GetBytes(left, leftBytes);
        Encoding.UTF8.GetBytes(right, rightBytes);
        return CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private static void ValidateMessage(string message, string paramName)
    {
        if (message.Length > MaxMessageLength)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                $"Maintenance message cannot exceed {MaxMessageLength} characters.");
        }

        foreach (char c in message)
        {
            if (char.IsControl(c) && c != '\n' && c != '\r' && c != '\t')
            {
                throw new ArgumentException("Maintenance message cannot contain control characters.", paramName);
            }
        }
    }

    private static void ValidateTokenName(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxHeaderOrCookieNameLength)
        {
            throw new ArgumentException($"{paramName} must be between 1 and {MaxHeaderOrCookieNameLength} characters.", paramName);
        }

        foreach (char c in value)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c == ';' || c == '=' || c == ':')
            {
                throw new ArgumentException($"{paramName} contains invalid header/cookie characters.", paramName);
            }
        }
    }

    private static void ValidateOptionalPath(string? path, string paramName)
    {
        if (path is not null)
        {
            ValidateRequiredPath(path, paramName);
        }
    }

    private static void ValidateRequiredPath(string path, string paramName)
    {
        if (string.IsNullOrWhiteSpace(path)
            || path.Length > MaxPathLength
            || !path.StartsWith('/', StringComparison.Ordinal))
        {
            throw new ArgumentException($"{paramName} must start with '/' and be at most {MaxPathLength} characters.", paramName);
        }

        foreach (char c in path)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                throw new ArgumentException($"{paramName} cannot contain whitespace or control characters.", paramName);
            }
        }
    }
}
