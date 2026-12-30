using System.Text.RegularExpressions;
using Kern.Core;
using StackExchange.Redis;

namespace Kern.Redis;

/// <summary>
/// Validates <see cref="KernRedisOptions"/> and aggregates all startup problems at once
/// without ever echoing raw connection strings, hosts, or passwords (Rules 10, 11, and 14).
/// </summary>
public static partial class KernRedisValidator
{
    public const int MinRealtimePayloadBytes = 256;
    public const int MaxRealtimePayloadBytes = 1_048_576;
    public const int MaxKeyPrefixLength = 64;

    [GeneratedRegex(@"\A[a-z][a-z0-9:._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPrefixPattern();

    public static IReadOnlyList<string> CollectErrors(KernRedisOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];

        bool hasMultiplexer = options.ConnectionMultiplexer is not null;
        bool hasFactory = options.ConnectionMultiplexerFactory is not null;

        if (hasMultiplexer && hasFactory)
        {
            errors.Add("Specify either ConnectionMultiplexer or ConnectionMultiplexerFactory, not both.");
        }

        if (!hasMultiplexer && !hasFactory)
        {
            ValidateConnectionString(options.ConnectionString, required: true, errors);
        }
        else if (options.ConnectionString is not null)
        {
            // Never silently ignore an invalid ConnectionString even when a multiplexer is supplied (Rule 11).
            ValidateConnectionString(options.ConnectionString, required: false, errors);
        }

        ValidateKeyPrefix(options.KeyPrefix, errors);

        if (options.MaxRealtimePayloadBytes is < MinRealtimePayloadBytes or > MaxRealtimePayloadBytes)
        {
            errors.Add($"MaxRealtimePayloadBytes must be between {MinRealtimePayloadBytes} and {MaxRealtimePayloadBytes}.");
        }

        return errors;
    }

    public static void Validate(KernRedisOptions options)
    {
        IReadOnlyList<string> errors = CollectErrors(options);
        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    public static void ValidateKeyPrefix(string? keyPrefix)
    {
        List<string> errors = [];
        ValidateKeyPrefix(keyPrefix, errors);
        if (errors.Count > 0)
        {
            throw new ArgumentException(errors[0], nameof(keyPrefix));
        }
    }

    internal static ConfigurationOptions ParseAndValidateConnectionString(string? connectionString, string paramName)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("Redis ConnectionString must not be null, empty, or whitespace.", paramName);
        }

        ConfigurationOptions parsed;
        try
        {
            parsed = ConfigurationOptions.Parse(connectionString);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or RedisConnectionException)
        {
            // Never propagate parser exception messages that may contain raw hosts or passwords (Rule 14).
            throw new ArgumentException("Redis ConnectionString is not a valid configuration string.", paramName);
        }

        if (parsed.EndPoints.Count == 0)
        {
            throw new ArgumentException("Redis ConnectionString must specify at least one endpoint.", paramName);
        }

        return parsed;
    }

    private static void ValidateConnectionString(string? connectionString, bool required, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            errors.Add(required
                ? "ConnectionString must be provided when no ConnectionMultiplexer or ConnectionMultiplexerFactory is supplied."
                : "ConnectionString must not be empty or whitespace when specified.");
            return;
        }

        try
        {
            ConfigurationOptions parsed = ConfigurationOptions.Parse(connectionString);
            if (parsed.EndPoints.Count == 0)
            {
                errors.Add("ConnectionString must specify at least one Redis endpoint.");
            }
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or RedisConnectionException)
        {
            // Never echo raw connection string keys, hosts, passwords, or parser details (Rule 14).
            errors.Add("ConnectionString is not a valid Redis configuration string.");
        }
    }

    private static void ValidateKeyPrefix(string? keyPrefix, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(keyPrefix))
        {
            errors.Add("KeyPrefix must not be null, empty, or whitespace.");
            return;
        }

        if (keyPrefix.Length > MaxKeyPrefixLength)
        {
            errors.Add($"KeyPrefix length must not exceed {MaxKeyPrefixLength} characters.");
        }

        if (!KeyPrefixPattern().IsMatch(keyPrefix)
            || keyPrefix.EndsWith(':', StringComparison.Ordinal)
            || keyPrefix.Contains("::", StringComparison.Ordinal))
        {
            errors.Add("KeyPrefix must start with a lowercase letter, contain only lowercase letters, digits, ':', '.', '_', or '-', and must not end with ':' or contain '::'.");
        }
    }
}
