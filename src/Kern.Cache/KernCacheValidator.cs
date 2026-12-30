using System.Diagnostics;
using System.Text.RegularExpressions;
using Kern.Core;
using Kern.Core.Diagnostics;
using Microsoft.Extensions.Caching.Distributed;
using Npgsql;

namespace Kern.Cache;

public static partial class KernCacheValidator
{
    private const long _minPayloadBytes = 1024;
    private const long _maxPayloadBytes = 64L * 1024 * 1024;
    private const int _minKeyLength = 16;
    private const int _maxKeyLength = 1024;
    private const int _maxKeyPrefixLength = 64;

    [GeneratedRegex(@"\A[a-z][a-z0-9:._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPrefixPattern();

    public static IReadOnlyList<string> CollectErrors(KernCacheOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];

        if (options.DefaultExpiration <= TimeSpan.Zero)
        {
            errors.Add("DefaultExpiration must be greater than zero.");
        }

        if (options.DefaultLocalCacheExpiration <= TimeSpan.Zero)
        {
            errors.Add("DefaultLocalCacheExpiration must be greater than zero.");
        }
        else if (options.DefaultExpiration > TimeSpan.Zero && options.DefaultLocalCacheExpiration > options.DefaultExpiration)
        {
            errors.Add("DefaultLocalCacheExpiration must be less than or equal to DefaultExpiration.");
        }

        if (options.MaximumPayloadBytes is < _minPayloadBytes or > _maxPayloadBytes)
        {
            errors.Add($"MaximumPayloadBytes must be between {_minPayloadBytes} and {_maxPayloadBytes}.");
        }

        if (options.MaximumKeyLength is < _minKeyLength or > _maxKeyLength)
        {
            errors.Add($"MaximumKeyLength must be between {_minKeyLength} and {_maxKeyLength}.");
        }

        ValidateKeyPrefix(options.KeyPrefix, errors);
        ValidatePostgresConnectionString(options.PostgresConnectionString, errors);

        return errors;
    }

    public static void Validate(KernCacheOptions options)
    {
        IReadOnlyList<string> errors = CollectErrors(options);
        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    internal static string NormalizeAndPrefixKey(string key, KernCacheOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        // Never echo cache keys in exception messages (Rule 14).
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Cache key must not be null, empty, or whitespace.", nameof(key));
        }

        if (key.Length > options.MaximumKeyLength)
        {
            throw new ArgumentException(
                $"Cache key length exceeds the configured maximum of {options.MaximumKeyLength} characters.",
                nameof(key));
        }

        return string.IsNullOrEmpty(options.KeyPrefix) ? key : $"{options.KeyPrefix}:{key}";
    }

    internal static void ValidatePayloadSize(byte[] value, KernCacheOptions options)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(options);

        if (value.LongLength > options.MaximumPayloadBytes)
        {
            throw new ArgumentException(
                $"Cache value size exceeds the configured maximum of {options.MaximumPayloadBytes} bytes.",
                nameof(value));
        }
    }

    internal static (DateTimeOffset? ExpiresAt, long? SlidingMs, DateTimeOffset? AbsoluteExpiration) ComputeExpiration(
        DistributedCacheEntryOptions? entryOptions,
        DateTimeOffset now,
        KernCacheOptions cacheOptions)
    {
        ArgumentNullException.ThrowIfNull(cacheOptions);

        DateTimeOffset utcNow = now.ToUniversalTime();
        DateTimeOffset? absoluteExpiration = null;
        long? slidingMs = null;

        if (entryOptions?.AbsoluteExpiration is { } absolute)
        {
            absoluteExpiration = absolute.ToUniversalTime();
        }
        else if (entryOptions?.AbsoluteExpirationRelativeToNow is { } relative)
        {
            absoluteExpiration = utcNow.Add(relative);
        }

        if (entryOptions?.SlidingExpiration is { } sliding)
        {
            if (sliding <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(entryOptions), "SlidingExpiration must be greater than zero.");
            }

            slidingMs = ToPositiveMillisecondsCeil(sliding);
        }

        if (absoluteExpiration is null && slidingMs is null)
        {
            DateTimeOffset defaultExpiresAt = utcNow.Add(cacheOptions.DefaultExpiration);
            return (defaultExpiresAt, null, defaultExpiresAt);
        }

        DateTimeOffset expiresAt;
        if (slidingMs is not null && absoluteExpiration is not null)
        {
            DateTimeOffset slidingExpires = utcNow.AddMilliseconds(slidingMs.Value);
            expiresAt = slidingExpires < absoluteExpiration.Value ? slidingExpires : absoluteExpiration.Value;
        }
        else if (slidingMs is not null)
        {
            expiresAt = utcNow.AddMilliseconds(slidingMs.Value);
        }
        else
        {
            expiresAt = absoluteExpiration!.Value;
        }

        return (expiresAt, slidingMs, absoluteExpiration);
    }

    internal static long ToPositiveMillisecondsCeil(TimeSpan sliding)
    {
        double ms = Math.Ceiling(sliding.TotalMilliseconds);
        if (ms <= 1d)
        {
            return 1L;
        }

        return ms >= long.MaxValue ? long.MaxValue : (long)ms;
    }

    internal static string EscapeLikePattern(string value) =>
        value
            .Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal);

    internal static Activity? StartCacheActivity(string operation)
    {
        Activity? activity = KernDiagnostics.CacheSource.StartActivity($"kern.cache.{operation}");
        activity?.SetTag("kern.cache.operation", operation);
        return activity;
    }

    internal static void CompleteCacheActivity(Activity? activity, string operation, string outcome)
    {
        activity?.SetTag("kern.cache.outcome", outcome);

        TagList tags = new()
        {
            { "kern.cache.operation", operation },
            { "kern.cache.outcome", outcome },
        };
        KernDiagnostics.CacheOperations.Add(1, tags);
    }

    private static void ValidateKeyPrefix(string? keyPrefix, List<string> errors)
    {
        if (keyPrefix is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(keyPrefix))
        {
            errors.Add("KeyPrefix must not be empty or whitespace when specified.");
            return;
        }

        if (keyPrefix.Length > _maxKeyPrefixLength)
        {
            errors.Add($"KeyPrefix length must not exceed {_maxKeyPrefixLength} characters.");
        }

        if (!KeyPrefixPattern().IsMatch(keyPrefix))
        {
            errors.Add("KeyPrefix must start with a lowercase letter and contain only lowercase letters, digits, ':', '.', '_', or '-'.");
        }
    }

    private static void ValidatePostgresConnectionString(string? connectionString, List<string> errors)
    {
        if (connectionString is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            errors.Add("PostgresConnectionString must not be empty or whitespace when specified.");
            return;
        }

        try
        {
            _ = new NpgsqlConnectionStringBuilder(connectionString);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            // Never propagate the parser message because it can echo connection string keys or values.
            errors.Add("PostgresConnectionString is not a valid Npgsql connection string.");
        }
    }
}
