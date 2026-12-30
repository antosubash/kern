using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kern.Core;

namespace Kern.Data.Outbox;

public static partial class KernOutboxValidator
{
    public const int MaxAllowedAttempts = 100;
    public const int MaxBatchSize = 1000;
    public const int MaxErrorTypeLength = 256;
    public const int MaxErrorMessageLength = 512;

    [GeneratedRegex(@"\A[a-z][a-z0-9:._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex KindPattern();

    public static bool IsValidKind(string? kind, int maxLength = 128) =>
        !string.IsNullOrWhiteSpace(kind)
        && kind.Length <= maxLength
        && KindPattern().IsMatch(kind);

    public static IReadOnlyList<string> CollectErrors(KernOutboxOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];

        if (options.PostgresConnectionString is not null)
        {
            foreach (string error in KernPostgresValidator.CollectErrors(
                new KernPostgresOptions { ConnectionString = options.PostgresConnectionString }))
            {
                errors.Add(error);
            }
        }

        if (options.BatchSize is < 1 or > MaxBatchSize)
        {
            errors.Add($"Outbox BatchSize must be between 1 and {MaxBatchSize}.");
        }

        if (options.PollInterval <= TimeSpan.Zero)
        {
            errors.Add("Outbox PollInterval must be greater than zero.");
        }

        if (options.LeaseDuration <= TimeSpan.Zero)
        {
            errors.Add("Outbox LeaseDuration must be greater than zero.");
        }

        if (options.MaxAttempts is < 1 or > MaxAllowedAttempts)
        {
            errors.Add($"Outbox MaxAttempts must be between 1 and {MaxAllowedAttempts}.");
        }

        if (options.BaseRetryDelay <= TimeSpan.Zero)
        {
            errors.Add("Outbox BaseRetryDelay must be greater than zero.");
        }

        if (options.MaxRetryDelay < options.BaseRetryDelay)
        {
            errors.Add("Outbox MaxRetryDelay must be greater than or equal to BaseRetryDelay.");
        }

        if (options.PruneDispatchedAfter is { } pruneAfter && pruneAfter <= TimeSpan.Zero)
        {
            errors.Add("Outbox PruneDispatchedAfter must be greater than zero when specified.");
        }

        if (options.PruneInterval <= TimeSpan.Zero)
        {
            errors.Add("Outbox PruneInterval must be greater than zero.");
        }

        if (options.MaxKindLength is < 1 or > 256)
        {
            errors.Add("Outbox MaxKindLength must be between 1 and 256.");
        }

        if (options.MaxDedupKeyLength is < 1 or > 1024)
        {
            errors.Add("Outbox MaxDedupKeyLength must be between 1 and 1024.");
        }

        if (options.MaxPayloadBytes is < 64 or > 16 * 1024 * 1024)
        {
            errors.Add("Outbox MaxPayloadBytes must be between 64 and 16777216 bytes.");
        }

        return errors;
    }

    public static void Validate(KernOutboxOptions options)
    {
        IReadOnlyList<string> errors = CollectErrors(options);
        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    /// <summary>
    /// Validates an enqueue request without echoing payload contents or deduplication keys in error messages (Rule 14).
    /// </summary>
    public static void ValidateEnqueueRequest(OutboxEnqueueRequest request, KernOutboxOptions options)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);

        if (!IsValidKind(request.Kind, options.MaxKindLength))
        {
            throw new ArgumentException(
                $"Outbox message kind must match '^[a-z][a-z0-9:._-]*$' and be at most {options.MaxKindLength} characters.",
                nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.PayloadJson))
        {
            throw new ArgumentException("Outbox payload JSON must not be blank.", nameof(request));
        }

        int payloadBytes = Encoding.UTF8.GetByteCount(request.PayloadJson);
        if (payloadBytes > options.MaxPayloadBytes)
        {
            throw new ArgumentException(
                $"Outbox payload exceeds the maximum allowed size of {options.MaxPayloadBytes} bytes.",
                nameof(request));
        }

        try
        {
            using JsonDocument _ = JsonDocument.Parse(request.PayloadJson);
        }
        catch (JsonException)
        {
            throw new ArgumentException("Outbox payload must be valid JSON.", nameof(request));
        }

        if (request.DedupKey is not null)
        {
            if (string.IsNullOrWhiteSpace(request.DedupKey))
            {
                throw new ArgumentException("Outbox deduplication key must not be blank when specified.", nameof(request));
            }

            if (request.DedupKey.Length > options.MaxDedupKeyLength)
            {
                throw new ArgumentException(
                    $"Outbox deduplication key exceeds the maximum length of {options.MaxDedupKeyLength} characters.",
                    nameof(request));
            }

            foreach (char ch in request.DedupKey)
            {
                if (ch is '\r' or '\n' or '\0' || char.IsControl(ch))
                {
                    throw new ArgumentException(
                        "Outbox deduplication key must not contain control characters.",
                        nameof(request));
                }
            }
        }

        if (request.MaxAttempts is < 1 or > MaxAllowedAttempts)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                $"Outbox MaxAttempts must be between 1 and {MaxAllowedAttempts}.");
        }

        if (request.Delay is { } delay && delay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "Outbox delay must not be negative.");
        }
    }

    internal static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
