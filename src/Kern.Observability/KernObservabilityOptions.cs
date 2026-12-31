using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Kern.Observability;

public sealed class KernObservabilityOptions
{
    internal const string OtlpEndpointEnvVar = "OTEL_EXPORTER_OTLP_ENDPOINT";

    private readonly List<string> _additionalSources = [];
    private readonly List<string> _additionalMeters = [];
    private readonly List<string> _excludedPaths = ["/up", "/ready"];

    public string ServiceName { get; set; } = "kern-app";

    public string? ServiceVersion { get; set; }

    public Uri? OtlpEndpoint { get; set; }

    public OtlpExportProtocol OtlpProtocol { get; set; } = OtlpExportProtocol.Grpc;

    public bool UseEnvironmentOtlpEndpoint { get; set; } = true;

    public bool EnableTracing { get; set; } = true;

    public bool EnableMetrics { get; set; } = true;

    public bool EnableLogging { get; set; } = true;

    public bool EnableAspNetCoreInstrumentation { get; set; } = true;

    public bool EnableHttpClientInstrumentation { get; set; } = true;

    public bool EnableNpgsqlInstrumentation { get; set; } = true;

    public bool EnableRuntimeInstrumentation { get; set; } = true;

    public IReadOnlyList<string> AdditionalSources => _additionalSources;

    public IReadOnlyList<string> AdditionalMeters => _additionalMeters;

    public IReadOnlyList<string> ExcludedPaths => _excludedPaths;

    public Action<TracerProviderBuilder>? ConfigureTracing { get; set; }

    public Action<MeterProviderBuilder>? ConfigureMetrics { get; set; }

    public Action<OpenTelemetryLoggerOptions>? ConfigureLogging { get; set; }

    public KernObservabilityOptions AddSource(string name)
    {
        AddDistinct(_additionalSources, name);
        return this;
    }

    public KernObservabilityOptions AddMeter(string name)
    {
        AddDistinct(_additionalMeters, name);
        return this;
    }

    public KernObservabilityOptions ExcludePath(string path)
    {
        AddDistinct(_excludedPaths, path);
        return this;
    }

    public KernObservabilityOptions ClearExcludedPaths()
    {
        _excludedPaths.Clear();
        return this;
    }

    internal static Uri? ResolveOtlpEndpoint(KernObservabilityOptions options, out string? envError)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.OtlpEndpoint is not null)
        {
            envError = null;
            return options.OtlpEndpoint;
        }

        if (!options.UseEnvironmentOtlpEndpoint)
        {
            envError = null;
            return null;
        }

        string? raw = Environment.GetEnvironmentVariable(OtlpEndpointEnvVar);
        if (string.IsNullOrWhiteSpace(raw))
        {
            envError = null;
            return null;
        }

        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out Uri? parsed) || !IsHttpOrHttps(parsed))
        {
            // Never echo the raw environment variable value in case it contains credentials.
            envError = $"{OtlpEndpointEnvVar} must be an absolute http or https URI.";
            return null;
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            envError = $"{OtlpEndpointEnvVar} must not contain userinfo credentials.";
            return null;
        }

        envError = null;
        return parsed;
    }

    internal static bool IsHttpOrHttps(Uri uri) =>
        string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
        || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    private static void AddDistinct(List<string> target, string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        foreach (string existing in target)
        {
            if (string.Equals(existing, value, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        target.Add(value);
    }
}
