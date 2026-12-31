using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Kern.Core.Audit;

/// <summary>
/// Configuration options for the multi-node Kern audit trail.
/// </summary>
public sealed class KernAuditOptions
{
    public const int DefaultMaxMetadataEntries = 16;
    public const int DefaultMaxMetadataValueLength = 256;

    /// <summary>
    /// Optional PostgreSQL connection string for <c>PostgresAuditStore</c>.
    /// When null/empty, <see cref="InMemoryAuditStore"/> is used for local dev and tests.
    /// </summary>
    public string? PostgresConnectionString { get; set; }

    /// <summary>
    /// Default retention window used by <see cref="IKernAuditLog.PruneAsync"/> and <c>audit:prune</c>.
    /// </summary>
    public TimeSpan RetentionPeriod { get; set; } = TimeSpan.FromDays(90);

    /// <summary>
    /// Maximum number of allowlisted metadata entries allowed on a single audit event.
    /// </summary>
    public int MaxMetadataEntries { get; set; } = DefaultMaxMetadataEntries;

    /// <summary>
    /// Maximum character length allowed for each metadata value.
    /// </summary>
    public int MaxMetadataValueLength { get; set; } = DefaultMaxMetadataValueLength;

    /// <summary>
    /// When true, ensures the audit schema on first store operation.
    /// </summary>
    public bool EnsureSchemaOnStart { get; set; } = true;
}

/// <summary>
/// Validates <see cref="KernAuditOptions"/> at startup and collects all problems together (Rule 10).
/// </summary>
public static class KernAuditValidator
{
    public static void Validate(KernAuditOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];

        if (options.RetentionPeriod <= TimeSpan.Zero || options.RetentionPeriod > TimeSpan.FromDays(3650))
        {
            errors.Add("Audit: RetentionPeriod must be greater than zero and at most 3650 days.");
        }

        if (options.MaxMetadataEntries is < 0 or > KernAuditRedactor.HardMaxMetadataEntries)
        {
            errors.Add(
                $"Audit: MaxMetadataEntries must be between 0 and {KernAuditRedactor.HardMaxMetadataEntries}.");
        }

        if (options.MaxMetadataValueLength is < 1 or > KernAuditRedactor.HardMaxMetadataValueLength)
        {
            errors.Add(
                $"Audit: MaxMetadataValueLength must be between 1 and {KernAuditRedactor.HardMaxMetadataValueLength}.");
        }

        if (options.PostgresConnectionString is not null && string.IsNullOrWhiteSpace(options.PostgresConnectionString))
        {
            errors.Add("Audit: PostgresConnectionString must not be whitespace when provided.");
        }

        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }
}

/// <summary>
/// Enforces Rule 11 strict input validation and Rule 14 secret/PII redaction on all audit records.
/// </summary>
public static class KernAuditRedactor
{
    public const int DefaultQueryLimit = 50;
    public const int MaxQueryLimit = 500;
    public const int MaxActionLength = 128;
    public const int MaxResourceTypeLength = 128;
    public const int MaxResourceKeyLength = 128;
    public const int MaxMetadataKeyLength = 64;
    public const int MaxTraceIdLength = 64;
    public const int MaxRawIdentifierLength = 512;
    public const int HardMaxMetadataEntries = 64;
    public const int HardMaxMetadataValueLength = 1024;
    public const int ShortHashLength = 12;

    private static readonly string[] _forbiddenKeyTokens =
    [
        "password",
        "passwd",
        "pwd",
        "secret",
        "token",
        "apikey",
        "api_key",
        "api-key",
        "authorization",
        "cookie",
        "credential",
        "privatekey",
        "private_key",
        "private-key",
        "email",
        "phone",
        "ssn",
        "bearer",
        "session",
        "jwt",
        "connectionstring",
        "connection_string",
        "connection-string",
        "recovery_code",
        "recoverycode",
        "totp",
    ];

    public static AuditEventWrite ValidateAndRedact(AuditEventInput input, KernAuditOptions options)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(options);

        string action = ValidateAction(input.Action);
        ValidateEnum(input.ActorType, nameof(input.ActorType));
        ValidateEnum(input.Outcome, nameof(input.Outcome));

        string? actorIdHash = HashIdentifier(input.ActorId, nameof(input.ActorId));
        string? resourceType = ValidateOptionalIdentifier(input.ResourceType, MaxResourceTypeLength, nameof(input.ResourceType));
        string? resourceIdHash = HashIdentifier(input.ResourceId, nameof(input.ResourceId));
        string? resourceKey = ValidateOptionalSafeText(input.ResourceKey, MaxResourceKeyLength, nameof(input.ResourceKey));
        string? traceId = ValidateOptionalTraceId(input.TraceId);

        Dictionary<string, string> metadata = ValidateMetadata(
            input.Metadata,
            options.MaxMetadataEntries,
            options.MaxMetadataValueLength);

        return new AuditEventWrite(
            action,
            input.ActorType,
            actorIdHash,
            resourceType,
            resourceIdHash,
            resourceKey,
            input.Outcome,
            traceId,
            metadata);
    }

    public static AuditQuery ValidateQuery(AuditQuery? query)
    {
        AuditQuery resolved = query ?? new AuditQuery();

        if (resolved.Limit is < 1 or > MaxQueryLimit)
        {
            throw new ArgumentOutOfRangeException(
                nameof(query),
                $"Audit query limit must be between 1 and {MaxQueryLimit}.");
        }

        if (resolved.Action is not null)
        {
            _ = ValidateAction(resolved.Action);
        }

        if (resolved.ActorType.HasValue)
        {
            ValidateEnum(resolved.ActorType.Value, nameof(AuditQuery.ActorType));
        }

        if (resolved.Outcome.HasValue)
        {
            ValidateEnum(resolved.Outcome.Value, nameof(AuditQuery.Outcome));
        }

        if (resolved.ResourceType is not null)
        {
            _ = ValidateOptionalIdentifier(resolved.ResourceType, MaxResourceTypeLength, nameof(AuditQuery.ResourceType));
        }

        if (resolved.ActorIdHash is not null)
        {
            ValidateHash(resolved.ActorIdHash, nameof(AuditQuery.ActorIdHash));
        }

        if (resolved.From.HasValue && resolved.To.HasValue && resolved.From.Value > resolved.To.Value)
        {
            throw new ArgumentException("Audit query 'From' timestamp must be earlier than or equal to 'To'.", nameof(query));
        }

        return resolved;
    }

    public static string? HashIdentifier(string? rawIdentifier, string paramName = "identifier")
    {
        if (string.IsNullOrEmpty(rawIdentifier))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(rawIdentifier))
        {
            throw new ArgumentException($"Audit {paramName} must not be whitespace.", paramName);
        }

        if (rawIdentifier.Length > MaxRawIdentifierLength)
        {
            throw new ArgumentException(
                $"Audit {paramName} exceeds maximum length of {MaxRawIdentifierLength} characters.",
                paramName);
        }

        byte[] bytes = Encoding.UTF8.GetBytes(rawIdentifier);
        byte[] hash = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(hash);
    }

    public static string ShortenHash(string? hash)
    {
        if (string.IsNullOrEmpty(hash))
        {
            return "-";
        }

        return hash.Length > ShortHashLength ? hash[..ShortHashLength] : hash;
    }

    public static bool IsForbiddenMetadataKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return true;
        }

        foreach (string forbidden in _forbiddenKeyTokens)
        {
            if (key.Contains(forbidden, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static string ValidateAction(string action)
    {
        if (string.IsNullOrWhiteSpace(action))
        {
            throw new ArgumentException("Audit action must not be blank.", nameof(action));
        }

        if (action.Length > MaxActionLength)
        {
            throw new ArgumentException(
                $"Audit action exceeds maximum length of {MaxActionLength} characters.",
                nameof(action));
        }

        foreach (char c in action)
        {
            bool valid = (c is >= 'a' and <= 'z') || (c is >= '0' and <= '9') || c is '.' or '_' or '-' or ':';
            if (!valid)
            {
                throw new ArgumentException(
                    $"Audit action '{action}' contains invalid character. Use lowercase ASCII letters, digits, '.', '_', '-', or ':'.",
                    nameof(action));
            }
        }

        return action;
    }

    public static string? ValidateOptionalIdentifier(string? value, int maxLength, string paramName)
    {
        if (value is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"Audit {paramName} must not be blank when provided.", paramName);
        }

        if (value.Length > maxLength)
        {
            throw new ArgumentException(
                $"Audit {paramName} exceeds maximum length of {maxLength} characters.",
                paramName);
        }

        foreach (char c in value)
        {
            bool valid = (c is >= 'a' and <= 'z') || (c is >= 'A' and <= 'Z') ||
                         (c is >= '0' and <= '9') || c is '.' or '_' or '-' or ':';
            if (!valid)
            {
                throw new ArgumentException(
                    $"Audit {paramName} contains invalid characters.",
                    paramName);
            }
        }

        return value;
    }

    public static string ToSnakeCase(AuditActorType actorType) => actorType switch
    {
        AuditActorType.User => "user",
        AuditActorType.ApiToken => "api_token",
        AuditActorType.System => "system",
        AuditActorType.Job => "job",
        AuditActorType.Anonymous => "anonymous",
        _ => throw new ArgumentOutOfRangeException(nameof(actorType), actorType, "Unknown audit actor type."),
    };

    public static AuditActorType ParseActorType(string value) => value switch
    {
        "user" => AuditActorType.User,
        "api_token" => AuditActorType.ApiToken,
        "system" => AuditActorType.System,
        "job" => AuditActorType.Job,
        "anonymous" => AuditActorType.Anonymous,
        _ => throw new ArgumentException($"Unknown audit actor type '{value}'.", nameof(value)),
    };

    public static string ToLowerString(AuditOutcome outcome) => outcome switch
    {
        AuditOutcome.Success => "success",
        AuditOutcome.Denied => "denied",
        AuditOutcome.Failure => "failure",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "Unknown audit outcome."),
    };

    public static bool TryParseOutcome(string? value, out AuditOutcome outcome)
    {
        if (string.Equals(value, "success", StringComparison.OrdinalIgnoreCase))
        {
            outcome = AuditOutcome.Success;
            return true;
        }

        if (string.Equals(value, "denied", StringComparison.OrdinalIgnoreCase))
        {
            outcome = AuditOutcome.Denied;
            return true;
        }

        if (string.Equals(value, "failure", StringComparison.OrdinalIgnoreCase))
        {
            outcome = AuditOutcome.Failure;
            return true;
        }

        outcome = default;
        return false;
    }

    private static Dictionary<string, string> ValidateMetadata(
        IReadOnlyDictionary<string, string>? metadata,
        int maxEntries,
        int maxValueLength)
    {
        if (metadata is null || metadata.Count == 0)
        {
            return [];
        }

        if (metadata.Count > maxEntries)
        {
            throw new ArgumentException(
                $"Audit metadata exceeds the maximum of {maxEntries} entries.",
                nameof(metadata));
        }

        Dictionary<string, string> result = new(metadata.Count, StringComparer.Ordinal);
        foreach ((string key, string value) in metadata)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length > MaxMetadataKeyLength)
            {
                throw new ArgumentException(
                    $"Audit metadata key must be non-blank and at most {MaxMetadataKeyLength} characters.",
                    nameof(metadata));
            }

            foreach (char c in key)
            {
                bool valid = (c is >= 'a' and <= 'z') || (c is >= 'A' and <= 'Z') ||
                             (c is >= '0' and <= '9') || c is '.' or '_' or '-';
                if (!valid)
                {
                    throw new ArgumentException(
                        $"Audit metadata key '{key}' contains invalid characters.",
                        nameof(metadata));
                }
            }

            if (IsForbiddenMetadataKey(key))
            {
                throw new ArgumentException(
                    $"Audit metadata key '{key}' is forbidden because it may contain secrets or PII (Rule 14).",
                    nameof(metadata));
            }

            if (value is null)
            {
                throw new ArgumentException($"Audit metadata value for '{key}' must not be null.", nameof(metadata));
            }

            if (value.Length > maxValueLength)
            {
                throw new ArgumentException(
                    $"Audit metadata value for '{key}' exceeds maximum length of {maxValueLength} characters.",
                    nameof(metadata));
            }

            if (ContainsControlChars(value))
            {
                throw new ArgumentException(
                    $"Audit metadata value for '{key}' must not contain control characters.",
                    nameof(metadata));
            }

            result[key] = value;
        }

        return result;
    }

    private static string? ValidateOptionalSafeText(string? value, int maxLength, string paramName)
    {
        if (value is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"Audit {paramName} must not be blank when provided.", paramName);
        }

        if (value.Length > maxLength)
        {
            throw new ArgumentException(
                $"Audit {paramName} exceeds maximum length of {maxLength} characters.",
                paramName);
        }

        if (ContainsControlChars(value))
        {
            throw new ArgumentException($"Audit {paramName} must not contain control characters.", paramName);
        }

        return value;
    }

    private static string? ValidateOptionalTraceId(string? traceId)
    {
        if (string.IsNullOrWhiteSpace(traceId))
        {
            return null;
        }

        if (traceId.Length > MaxTraceIdLength)
        {
            throw new ArgumentException(
                $"Audit traceId exceeds maximum length of {MaxTraceIdLength} characters.",
                nameof(traceId));
        }

        foreach (char c in traceId)
        {
            bool valid = (c is >= '0' and <= '9') || (c is >= 'a' and <= 'f') || (c is >= 'A' and <= 'F');
            if (!valid)
            {
                throw new ArgumentException("Audit traceId must be a valid hexadecimal trace identifier.", nameof(traceId));
            }
        }

        return string.Create(traceId.Length, traceId, static (span, source) =>
        {
            for (int i = 0; i < source.Length; i++)
            {
                char c = source[i];
                span[i] = c is >= 'A' and <= 'F' ? (char)(c + ('a' - 'A')) : c;
            }
        });
    }

    private static void ValidateHash(string hash, string paramName)
    {
        if (hash.Length != 64)
        {
            throw new ArgumentException($"Audit {paramName} must be a 64-character lowercase SHA-256 hex digest.", paramName);
        }

        foreach (char c in hash)
        {
            bool valid = (c is >= '0' and <= '9') || (c is >= 'a' and <= 'f');
            if (!valid)
            {
                throw new ArgumentException($"Audit {paramName} must be a 64-character lowercase SHA-256 hex digest.", paramName);
            }
        }
    }

    private static bool ContainsControlChars(string value)
    {
        foreach (char c in value)
        {
            if (char.IsControl(c))
            {
                return true;
            }
        }

        return false;
    }

    private static void ValidateEnum<TEnum>(TEnum value, string paramName)
        where TEnum : struct, Enum
    {
        if (!Enum.IsDefined(value))
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                value,
                string.Format(CultureInfo.InvariantCulture, "Invalid value for {0}.", paramName));
        }
    }
}
