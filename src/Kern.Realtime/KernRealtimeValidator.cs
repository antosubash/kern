using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kern.Core;
using Kern.Data;

namespace Kern.Realtime;

public static partial class KernRealtimeValidator
{
    private const int _minHubPathLength = 2;
    private const int _maxHubPathLength = 128;
    private const int _minPayloadBytes = 256;
    private const int _maxAllowedPayloadBytes = 7500;
    private const int _maxChannelLength = 128;

    private static readonly JsonSerializerOptions _envelopeSerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    [GeneratedRegex(@"\A[a-z][a-z0-9:._-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChannelNamePattern();

    [GeneratedRegex(@"\A[a-z][a-z0-9:._-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex EventNamePattern();

    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,62}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PostgresChannelPattern();

    [GeneratedRegex(@"\A[a-z0-9._-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex LiteralSegmentPattern();

    [GeneratedRegex(@"\A[a-z][a-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex FirstLiteralSegmentPattern();

    [GeneratedRegex(@"\A\{(?<name>[a-zA-Z][a-zA-Z0-9_]*)\}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ParameterSegmentPattern();

    public static void Validate(KernRealtimeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];

        ValidateHubPath(options.HubPath, errors);

        if (!IsValidPostgresChannel(options.PostgresChannel))
        {
            errors.Add($"PostgresChannel '{options.PostgresChannel}' must match '^[a-z][a-z0-9_]{{0,62}}$'.");
        }

        if (options.MaxPayloadBytes is < _minPayloadBytes or > _maxAllowedPayloadBytes)
        {
            errors.Add($"MaxPayloadBytes must be between {_minPayloadBytes} and {_maxAllowedPayloadBytes}.");
        }

        if (options.ReconnectMin <= TimeSpan.Zero)
        {
            errors.Add("ReconnectMin must be greater than zero.");
        }

        if (options.ReconnectMax < options.ReconnectMin)
        {
            errors.Add("ReconnectMax must be greater than or equal to ReconnectMin.");
        }

        ValidatePostgresConnectionString(options.PostgresConnectionString, errors);
        ValidateChannels(options.Channels, errors);

        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    public static bool IsValidChannelName(string? channel) =>
        !string.IsNullOrEmpty(channel)
        && channel.Length <= _maxChannelLength
        && !channel.EndsWith(':', StringComparison.Ordinal)
        && !channel.Contains("::", StringComparison.Ordinal)
        && ChannelNamePattern().IsMatch(channel);

    public static bool IsValidEventName(string? eventName) =>
        !string.IsNullOrEmpty(eventName) && EventNamePattern().IsMatch(eventName);

    public static bool IsValidPostgresChannel(string? name) =>
        !string.IsNullOrEmpty(name) && PostgresChannelPattern().IsMatch(name);

    internal static string NormalizePatternSkeleton(string pattern)
    {
        ArgumentNullException.ThrowIfNull(pattern);

        string[] segments = pattern.Split(':');
        for (int i = 0; i < segments.Length; i++)
        {
            if (IsParameterSegment(segments[i], out _))
            {
                segments[i] = "{*}";
            }
        }

        return string.Join(':', segments);
    }

    internal static bool IsParameterSegment(string segment, out string paramName)
    {
        ArgumentNullException.ThrowIfNull(segment);

        Match match = ParameterSegmentPattern().Match(segment);
        if (match.Success)
        {
            paramName = match.Groups["name"].Value;
            return true;
        }

        paramName = string.Empty;
        return false;
    }

    internal static string SerializeAndValidate(RealtimeMessage message, int maxPayloadBytes)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (!IsValidChannelName(message.Channel) &&
            !string.Equals(message.Channel, KernRealtimeControl.ControlChannel, StringComparison.Ordinal))
        {
            throw new ArgumentException($"Invalid realtime channel name '{message.Channel}'.", nameof(message));
        }

        if (!IsValidEventName(message.Event))
        {
            throw new ArgumentException($"Invalid realtime event name '{message.Event}'.", nameof(message));
        }

        string json = JsonSerializer.Serialize(message, _envelopeSerializerOptions);
        int byteCount = Encoding.UTF8.GetByteCount(json);
        if (byteCount > maxPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(message),
                byteCount,
                $"Serialized realtime message exceeds MaxPayloadBytes ({maxPayloadBytes}).");
        }

        return json;
    }

    private static void ValidateHubPath(string? hubPath, List<string> errors)
    {
        if (hubPath is null)
        {
            errors.Add("HubPath must not be null.");
            return;
        }

        if (!hubPath.StartsWith('/', StringComparison.Ordinal))
        {
            errors.Add("HubPath must start with '/'.");
        }

        if (hubPath.Length is < _minHubPathLength or > _maxHubPathLength)
        {
            errors.Add($"HubPath length must be between {_minHubPathLength} and {_maxHubPathLength} characters.");
        }

        if (hubPath.Any(char.IsWhiteSpace))
        {
            errors.Add("HubPath must not contain whitespace.");
        }

        if (hubPath.Contains('?', StringComparison.Ordinal) || hubPath.Contains('#', StringComparison.Ordinal))
        {
            errors.Add("HubPath must not contain '?' or '#'.");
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
            KernPostgresValidator.Validate(new KernPostgresOptions
            {
                ConnectionString = connectionString
            });
        }
        catch (InvalidOperationException ex)
        {
            // KernPostgresValidator never echoes raw connection string keys or values.
            errors.Add(ex.Message);
        }
    }

    private static void ValidateChannels(IList<KernChannelRegistration> channels, List<string> errors)
    {
        HashSet<string> seenSkeletons = new(StringComparer.Ordinal);

        for (int i = 0; i < channels.Count; i++)
        {
            KernChannelRegistration? registration = channels[i];
            if (registration is null)
            {
                errors.Add($"Channels[{i}] must not be null.");
                continue;
            }

            string? pattern = registration.Pattern;
            if (string.IsNullOrEmpty(pattern))
            {
                errors.Add($"Channels[{i}].Pattern must not be null or empty.");
                continue;
            }

            if (pattern.Length > _maxChannelLength)
            {
                errors.Add($"Channels[{i}].Pattern length must not exceed {_maxChannelLength} characters.");
                continue;
            }

            string[] segments = pattern.Split(':');
            HashSet<string> paramNames = new(StringComparer.Ordinal);
            bool patternValid = true;

            for (int s = 0; s < segments.Length; s++)
            {
                string segment = segments[s];
                if (IsParameterSegment(segment, out string paramName))
                {
                    if (!paramNames.Add(paramName))
                    {
                        errors.Add($"Channels[{i}].Pattern '{pattern}' contains duplicate parameter '{{{paramName}}}'.");
                        patternValid = false;
                    }

                    continue;
                }

                Regex literalRegex = s == 0 ? FirstLiteralSegmentPattern() : LiteralSegmentPattern();
                if (!literalRegex.IsMatch(segment))
                {
                    errors.Add($"Channels[{i}].Pattern '{pattern}' has invalid segment '{segment}' at index {s}.");
                    patternValid = false;
                }
            }

            if (patternValid)
            {
                string skeleton = NormalizePatternSkeleton(pattern);
                if (!seenSkeletons.Add(skeleton))
                {
                    errors.Add($"Channels[{i}].Pattern '{pattern}' collides with an existing pattern skeleton '{skeleton}'.");
                }
            }
        }
    }
}
