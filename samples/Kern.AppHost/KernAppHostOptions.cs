using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Kern.AppHost;

/// <summary>
/// Strictly validated configuration overrides for the optional local Aspire cluster.
/// Refuses blank, malformed, out-of-range, and unknown <c>KERN_APPHOST_*</c> settings (Rules 10, 11, and 20)
/// and never includes secret values in diagnostics or <see cref="ToString"/> output (Rule 14).
/// </summary>
public sealed partial class KernAppHostOptions
{
    public const string EnvironmentPrefix = "KERN_APPHOST_";
    public const string BucketEnvKey = "KERN_APPHOST_BUCKET";
    public const string WebNodesEnvKey = "KERN_APPHOST_WEB_NODES";
    public const string MinioApiPortEnvKey = "KERN_APPHOST_MINIO_API_PORT";
    public const string MinioConsolePortEnvKey = "KERN_APPHOST_MINIO_CONSOLE_PORT";

    public const string DefaultBucketName = "kern-playground";
    public const int DefaultWebNodeCount = 2;
    public const int MinWebNodeCount = 1;
    public const int MaxWebNodeCount = 10;
    public const int DefaultMinioApiPort = 9000;
    public const int DefaultMinioConsolePort = 9001;
    public const int MinPort = 1024;
    public const int MaxPort = 65535;
    public const int MinBucketLength = 3;
    public const int MaxBucketLength = 63;
    public const int MaxSettingValueLength = 128;

    private static readonly HashSet<string> _knownKeys = new(StringComparer.Ordinal)
    {
        BucketEnvKey,
        WebNodesEnvKey,
        MinioApiPortEnvKey,
        MinioConsolePortEnvKey,
    };

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]\z", RegexOptions.CultureInvariant)]
    private static partial Regex BucketNamePattern();

    public string BucketName { get; init; } = DefaultBucketName;

    public int WebNodeCount { get; init; } = DefaultWebNodeCount;

    public int MinioApiPort { get; init; } = DefaultMinioApiPort;

    public int MinioConsolePort { get; init; } = DefaultMinioConsolePort;

    public static KernAppHostOptions FromEnvironment()
    {
        Dictionary<string, string?> settings = new(StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key &&
                key.StartsWith(EnvironmentPrefix, StringComparison.Ordinal))
            {
                settings[key] = entry.Value as string;
            }
        }

        return Parse(settings);
    }

    public static KernAppHostOptions Parse(IReadOnlyDictionary<string, string?> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        List<string> errors = [];

        foreach (KeyValuePair<string, string?> entry in settings)
        {
            if (!_knownKeys.Contains(entry.Key))
            {
                errors.Add($"Unknown AppHost setting '{entry.Key}'. Supported settings: {string.Join(", ", _knownKeys.Order(StringComparer.Ordinal))}.");
            }
        }

        string bucketName = ParseBucketName(settings, errors);
        int webNodeCount = ParseIntSetting(settings, WebNodesEnvKey, DefaultWebNodeCount, MinWebNodeCount, MaxWebNodeCount, errors);
        int minioApiPort = ParseIntSetting(settings, MinioApiPortEnvKey, DefaultMinioApiPort, MinPort, MaxPort, errors);
        int minioConsolePort = ParseIntSetting(settings, MinioConsolePortEnvKey, DefaultMinioConsolePort, MinPort, MaxPort, errors);

        if (minioApiPort == minioConsolePort)
        {
            errors.Add($"{MinioApiPortEnvKey} and {MinioConsolePortEnvKey} must use different ports.");
        }

        if (errors.Count > 0)
        {
            throw new InvalidOperationException(
                "Invalid Kern AppHost configuration:" + Environment.NewLine +
                string.Join(Environment.NewLine, errors.Select(static e => $"- {e}")));
        }

        return new KernAppHostOptions
        {
            BucketName = bucketName,
            WebNodeCount = webNodeCount,
            MinioApiPort = minioApiPort,
            MinioConsolePort = minioConsolePort,
        };
    }

    public static string GenerateEphemeralSecret() =>
        Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    public static string GetWebNodeName(int index)
    {
        if (index is < 0 or >= MaxWebNodeCount)
        {
            throw new ArgumentOutOfRangeException(nameof(index), $"Web node index must be between 0 and {MaxWebNodeCount - 1}.");
        }

        return $"web-{(char)('a' + index)}";
    }

    public override string ToString() =>
        $"KernAppHostOptions {{ BucketName = {BucketName}, WebNodeCount = {WebNodeCount}, MinioApiPort = {MinioApiPort}, MinioConsolePort = {MinioConsolePort} }}";

    private static string ParseBucketName(IReadOnlyDictionary<string, string?> settings, List<string> errors)
    {
        if (!settings.TryGetValue(BucketEnvKey, out string? rawValue))
        {
            return DefaultBucketName;
        }

        if (string.IsNullOrWhiteSpace(rawValue))
        {
            errors.Add($"{BucketEnvKey} must not be blank when specified.");
            return DefaultBucketName;
        }

        if (rawValue.Length > MaxSettingValueLength)
        {
            errors.Add($"{BucketEnvKey} must not exceed {MaxSettingValueLength} characters.");
            return DefaultBucketName;
        }

        if (!string.Equals(rawValue, rawValue.Trim(), StringComparison.Ordinal))
        {
            errors.Add($"{BucketEnvKey} must not have leading or trailing whitespace.");
            return DefaultBucketName;
        }

        if (rawValue.Length is < MinBucketLength or > MaxBucketLength ||
            !BucketNamePattern().IsMatch(rawValue) ||
            rawValue.Contains("..", StringComparison.Ordinal) ||
            IPAddress.TryParse(rawValue, out _))
        {
            errors.Add($"{BucketEnvKey} must be a valid lowercase S3 bucket name ({MinBucketLength}-{MaxBucketLength} chars, letters/digits/'.'/'-', no '..', not an IP address).");
            return DefaultBucketName;
        }

        return rawValue;
    }

    private static int ParseIntSetting(
        IReadOnlyDictionary<string, string?> settings,
        string key,
        int defaultValue,
        int min,
        int max,
        List<string> errors)
    {
        if (!settings.TryGetValue(key, out string? rawValue))
        {
            return defaultValue;
        }

        if (string.IsNullOrWhiteSpace(rawValue))
        {
            errors.Add($"{key} must not be blank when specified.");
            return defaultValue;
        }

        if (rawValue.Length > MaxSettingValueLength)
        {
            errors.Add($"{key} must not exceed {MaxSettingValueLength} characters.");
            return defaultValue;
        }

        if (!int.TryParse(rawValue, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed))
        {
            errors.Add($"{key} must be an integer between {min} and {max}.");
            return defaultValue;
        }

        if (parsed < min || parsed > max)
        {
            errors.Add($"{key} must be between {min} and {max}.");
            return defaultValue;
        }

        return parsed;
    }
}
