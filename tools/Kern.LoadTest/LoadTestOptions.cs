using System.Globalization;
using System.Text;

namespace Kern.LoadTest;

public sealed record LoadTestOptions(
    int DurationSeconds,
    int WarmupSeconds,
    int Concurrency,
    int RealtimeClients,
    int QueueJobs,
    IReadOnlyList<Uri> WebUrls,
    string? DatabaseConnectionString,
    string? RedisConnectionString,
    string? MarkdownOutPath,
    string? JsonOutPath)
{
    public const int DefaultDurationSeconds = 10;
    public const int MinDurationSeconds = 1;
    public const int MaxDurationSeconds = 300;

    public const int DefaultWarmupSeconds = 2;
    public const int MinWarmupSeconds = 0;
    public const int MaxWarmupSeconds = 60;

    public const int DefaultConcurrency = 8;
    public const int MinConcurrency = 1;
    public const int MaxConcurrency = 128;

    public const int DefaultRealtimeClients = 4;
    public const int MinRealtimeClients = 1;
    public const int MaxRealtimeClients = 64;

    public const int DefaultQueueJobs = 100;
    public const int MinQueueJobs = 1;
    public const int MaxQueueJobs = 5000;

    public const int MaxArgumentLength = 512;
    public const int MaxWebNodes = 10;

    public const string PostgresEnvKey = "KERN_TEST_POSTGRES_URL";
    public const string RedisEnvKey = "KERN_TEST_REDIS_URL";

    private static readonly HashSet<string> _knownFlags = new(StringComparer.Ordinal)
    {
        "--duration",
        "--warmup",
        "--concurrency",
        "--realtime-clients",
        "--queue-jobs",
        "--web-urls",
        "--database-url",
        "--redis-url",
        "--markdown-out",
        "--json-out",
    };

    public bool IsExternalCluster => WebUrls.Count > 0;

    public override string ToString()
    {
        StringBuilder sb = new();
        sb.Append(CultureInfo.InvariantCulture, $"LoadTestOptions {{ Mode = {(IsExternalCluster ? "external" : "self-hosted")}, ");
        sb.Append(CultureInfo.InvariantCulture, $"DurationSeconds = {DurationSeconds}, WarmupSeconds = {WarmupSeconds}, ");
        sb.Append(CultureInfo.InvariantCulture, $"Concurrency = {Concurrency}, RealtimeClients = {RealtimeClients}, ");
        sb.Append(CultureInfo.InvariantCulture, $"QueueJobs = {QueueJobs}, WebNodeCount = {WebUrls.Count}, ");
        sb.Append(CultureInfo.InvariantCulture, $"HasDatabaseUrl = {!string.IsNullOrWhiteSpace(DatabaseConnectionString)}, ");
        sb.Append(CultureInfo.InvariantCulture, $"HasRedisUrl = {!string.IsNullOrWhiteSpace(RedisConnectionString)} }}");
        return sb.ToString();
    }

    public static LoadTestParseResult Parse(
        IReadOnlyList<string> args,
        Func<string, string?>? getEnvironmentVariable = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        Func<string, string?> env = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;

        List<string> errors = [];
        HashSet<string> seenFlags = new(StringComparer.Ordinal);
        Dictionary<string, string> values = new(StringComparer.Ordinal);

        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (string.IsNullOrWhiteSpace(arg))
            {
                errors.Add($"Argument at index {i} must not be blank.");
                continue;
            }

            if (arg.Length > MaxArgumentLength)
            {
                errors.Add($"Argument at index {i} exceeds maximum length of {MaxArgumentLength} characters.");
                continue;
            }

            if (ContainsControlChars(arg))
            {
                errors.Add($"Argument at index {i} must not contain control characters.");
                continue;
            }

            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                errors.Add($"Unexpected positional argument '{arg}'.");
                continue;
            }

            if (!_knownFlags.Contains(arg))
            {
                errors.Add($"Unknown flag '{arg}'.");
                continue;
            }

            if (!seenFlags.Add(arg))
            {
                errors.Add($"Duplicate flag '{arg}'.");
                continue;
            }

            if (i + 1 >= args.Count)
            {
                errors.Add($"Flag '{arg}' requires a value.");
                continue;
            }

            string value = args[++i];
            if (string.IsNullOrWhiteSpace(value))
            {
                errors.Add($"Flag '{arg}' must not be blank.");
                continue;
            }

            if (value.Length > MaxArgumentLength)
            {
                errors.Add($"Value for '{arg}' exceeds maximum length of {MaxArgumentLength} characters.");
                continue;
            }

            if (ContainsControlChars(value))
            {
                errors.Add($"Value for '{arg}' must not contain control characters.");
                continue;
            }

            values[arg] = value;
        }

        int duration = ParseIntFlag(values, "--duration", DefaultDurationSeconds, MinDurationSeconds, MaxDurationSeconds, errors);
        int warmup = ParseIntFlag(values, "--warmup", DefaultWarmupSeconds, MinWarmupSeconds, MaxWarmupSeconds, errors);
        int concurrency = ParseIntFlag(values, "--concurrency", DefaultConcurrency, MinConcurrency, MaxConcurrency, errors);
        int realtimeClients = ParseIntFlag(values, "--realtime-clients", DefaultRealtimeClients, MinRealtimeClients, MaxRealtimeClients, errors);
        int queueJobs = ParseIntFlag(values, "--queue-jobs", DefaultQueueJobs, MinQueueJobs, MaxQueueJobs, errors);

        List<Uri> webUrls = ParseWebUrls(values, errors);

        string? databaseUrl = ResolveOptionalSetting(values, "--database-url", env(PostgresEnvKey));
        string? redisUrl = ResolveOptionalSetting(values, "--redis-url", env(RedisEnvKey));

        if (webUrls.Count == 0)
        {
            if (string.IsNullOrWhiteSpace(databaseUrl))
            {
                errors.Add($"Self-hosted cluster mode requires '--database-url' or environment variable '{PostgresEnvKey}'.");
            }

            if (string.IsNullOrWhiteSpace(redisUrl))
            {
                errors.Add($"Self-hosted cluster mode requires '--redis-url' or environment variable '{RedisEnvKey}'.");
            }
        }

        string? markdownOut = ParseOutputPath(values, "--markdown-out", errors);
        string? jsonOut = ParseOutputPath(values, "--json-out", errors);

        if (errors.Count > 0)
        {
            return LoadTestParseResult.Failure(errors);
        }

        return LoadTestParseResult.Success(new LoadTestOptions(
            DurationSeconds: duration,
            WarmupSeconds: warmup,
            Concurrency: concurrency,
            RealtimeClients: realtimeClients,
            QueueJobs: queueJobs,
            WebUrls: webUrls,
            DatabaseConnectionString: databaseUrl,
            RedisConnectionString: redisUrl,
            MarkdownOutPath: markdownOut,
            JsonOutPath: jsonOut));
    }

    public static string Usage =>
        """
        Usage: kern-loadtest [options]

        Options:
          --duration <seconds>          Measured duration per HTTP scenario (default: 10, range: 1..300)
          --warmup <seconds>            Warmup duration per HTTP scenario (default: 2, range: 0..60)
          --concurrency <n>             Concurrent HTTP workers (default: 8, range: 1..128)
          --realtime-clients <n>        Concurrent SignalR clients on web-b (default: 4, range: 1..64)
          --queue-jobs <n>              Jobs enqueued for worker drain scenario (default: 100, range: 1..5000)
          --web-urls <csv>              Comma-separated external cluster web node URLs (http/https)
          --database-url <conn>         PostgreSQL connection string (fallback: KERN_TEST_POSTGRES_URL)
          --redis-url <conn>            Redis connection string (fallback: KERN_TEST_REDIS_URL)
          --markdown-out <path>         Write Markdown report table to path
          --json-out <path>             Write JSON report to path
        """;

    private static int ParseIntFlag(
        Dictionary<string, string> values,
        string flag,
        int defaultValue,
        int min,
        int max,
        List<string> errors)
    {
        if (!values.TryGetValue(flag, out string? raw))
        {
            return defaultValue;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            errors.Add($"Flag '{flag}' must be an integer (got '{raw}').");
            return defaultValue;
        }

        if (parsed < min || parsed > max)
        {
            errors.Add($"Flag '{flag}' must be between {min} and {max} (got {parsed}).");
            return defaultValue;
        }

        return parsed;
    }

    private static List<Uri> ParseWebUrls(Dictionary<string, string> values, List<string> errors)
    {
        if (!values.TryGetValue("--web-urls", out string? raw))
        {
            return [];
        }

        string[] segments = raw.Split(',', StringSplitOptions.None);
        if (segments.Length > MaxWebNodes)
        {
            errors.Add($"Flag '--web-urls' supports at most {MaxWebNodes} nodes (got {segments.Length}).");
            return [];
        }

        List<Uri> urls = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        foreach (string segment in segments)
        {
            if (string.IsNullOrWhiteSpace(segment))
            {
                errors.Add("Flag '--web-urls' must not contain blank entries.");
                continue;
            }

            if (!string.Equals(segment, segment.Trim(), StringComparison.Ordinal))
            {
                errors.Add("Flag '--web-urls' entries must not have leading or trailing whitespace.");
                continue;
            }

            if (!Uri.TryCreate(segment, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                errors.Add($"Flag '--web-urls' entry '{segment}' must be an absolute http:// or https:// URL.");
                continue;
            }

            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                errors.Add("Flag '--web-urls' entries must not embed credentials.");
                continue;
            }

            if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            {
                errors.Add("Flag '--web-urls' entries must not contain query strings or fragments.");
                continue;
            }

            string normalized = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
            if (!seen.Add(normalized))
            {
                errors.Add($"Flag '--web-urls' contains duplicate node URL '{normalized}'.");
                continue;
            }

            urls.Add(new Uri(normalized + "/"));
        }

        return urls;
    }

    private static string? ResolveOptionalSetting(Dictionary<string, string> values, string flag, string? envFallback)
    {
        if (values.TryGetValue(flag, out string? explicitValue))
        {
            return explicitValue;
        }

        return string.IsNullOrWhiteSpace(envFallback) ? null : envFallback;
    }

    private static string? ParseOutputPath(Dictionary<string, string> values, string flag, List<string> errors)
    {
        if (!values.TryGetValue(flag, out string? raw))
        {
            return null;
        }

        if (!string.Equals(raw, raw.Trim(), StringComparison.Ordinal))
        {
            errors.Add($"Flag '{flag}' must not have leading or trailing whitespace.");
            return null;
        }

        char[] invalidChars = Path.GetInvalidPathChars();
        if (raw.IndexOfAny(invalidChars) >= 0)
        {
            errors.Add($"Flag '{flag}' contains invalid path characters.");
            return null;
        }

        return raw;
    }

    private static bool ContainsControlChars(string value)
    {
        foreach (char ch in value)
        {
            if (char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }
}

public sealed record LoadTestParseResult(LoadTestOptions? Options, IReadOnlyList<string> Errors)
{
    public bool IsValid => Options is not null && Errors.Count == 0;

    public static LoadTestParseResult Success(LoadTestOptions options) => new(options, []);

    public static LoadTestParseResult Failure(IReadOnlyList<string> errors) => new(null, errors);
}
