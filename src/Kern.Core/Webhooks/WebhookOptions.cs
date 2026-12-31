using System.Text.RegularExpressions;

namespace Kern.Core.Webhooks;

/// <summary>
/// Configuration for a single named incoming webhook verification scheme.
/// Signing secrets are omitted from <see cref="ToString"/> (Rule 14).
/// </summary>
public sealed class WebhookVerificationScheme
{
    public string Name { get; init; } = string.Empty;

    /// <summary>
    /// Active HMAC-SHA256 signing secret.
    /// </summary>
    public string? Secret { get; set; }

    /// <summary>
    /// Optional previous signing secret accepted during zero-downtime secret rotation.
    /// </summary>
    public string? PreviousSecret { get; set; }

    /// <summary>
    /// Optional dynamic secret resolver invoked per request when static secrets are not configured.
    /// </summary>
    public Func<IServiceProvider, CancellationToken, ValueTask<string?>>? SecretResolver { get; set; }

    public string SignatureHeaderName { get; set; } = WebhookDefaults.SignatureHeaderName;

    public string? TimestampHeaderName { get; set; } = WebhookDefaults.TimestampHeaderName;

    public string? DeliveryIdHeaderName { get; set; } = WebhookDefaults.DeliveryIdHeaderName;

    public WebhookSignatureFormat Format { get; set; } = WebhookSignatureFormat.TimestampedV1;

    public TimeSpan TimestampTolerance { get; set; } = WebhookDefaults.DefaultTimestampTolerance;

    public bool ReplayProtection { get; set; } = true;

    public TimeSpan ReplayTtl { get; set; } = WebhookDefaults.DefaultReplayTtl;

    public long MaxRequestBodyBytes { get; set; } = WebhookDefaults.DefaultMaxRequestBodyBytes;

    public override string ToString() =>
        $"WebhookVerificationScheme {{ Name = {Name}, Format = {Format}, ReplayProtection = {ReplayProtection}, SignatureHeaderName = {SignatureHeaderName} }}";
}

/// <summary>
/// Configuration options for incoming webhook verification and durable outgoing webhook delivery.
/// </summary>
public sealed class KernWebhookOptions
{
    private readonly Dictionary<string, WebhookVerificationScheme> _schemes = new(StringComparer.Ordinal);

    /// <summary>
    /// PostgreSQL connection string for durable multi-node webhook endpoints and delivery logs.
    /// When null, registers <see cref="InMemoryWebhookStore"/> for tests and zero-config local dev.
    /// </summary>
    public string? PostgresConnectionString { get; set; }

    /// <summary>
    /// Uses the injected <see cref="TimeProvider"/> instead of PostgreSQL <c>now()</c>. Intended strictly for tests.
    /// </summary>
    public bool UseClientClock { get; set; }

    /// <summary>
    /// Explicit opt-in allowing non-HTTPS (<c>http://</c>) outgoing webhook URLs for local dev or test harnesses.
    /// Must remain <c>false</c> in production.
    /// </summary>
    public bool AllowInsecureHttp { get; set; }

    /// <summary>
    /// Explicit opt-in allowing outgoing webhooks to connect to loopback/private IP addresses for local test harnesses.
    /// Must remain <c>false</c> in production to enforce SSRF protection.
    /// </summary>
    public bool AllowPrivateNetworks { get; set; }

    public int MaxPayloadBytes { get; set; } = WebhookDefaults.DefaultMaxPayloadBytes;

    public int MaxAttempts { get; set; } = WebhookDefaults.DefaultMaxAttempts;

    public TimeSpan InitialBackoff { get; set; } = WebhookDefaults.DefaultInitialBackoff;

    public TimeSpan MaxBackoff { get; set; } = WebhookDefaults.DefaultMaxBackoff;

    public int AutoDisableThreshold { get; set; } = WebhookDefaults.DefaultAutoDisableThreshold;

    public TimeSpan RequestTimeout { get; set; } = WebhookDefaults.DefaultRequestTimeout;

    /// <summary>
    /// Optional queue name for outgoing webhook delivery jobs. Defaults to <c>KernJobsOptions.DefaultQueue</c>.
    /// </summary>
    public string? Queue { get; set; }

    /// <summary>
    /// When true and <c>IKernOutbox</c> is registered, <c>IKernWebhookDispatcher</c> stages events through the outbox.
    /// </summary>
    public bool UseOutbox { get; set; }

    public IReadOnlyDictionary<string, WebhookVerificationScheme> Schemes => _schemes;

    public KernWebhookOptions AddScheme(string name, Action<WebhookVerificationScheme> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        WebhookVerificationScheme scheme = new() { Name = name ?? string.Empty };
        configure(scheme);
        if (!string.IsNullOrEmpty(name))
        {
            _schemes[name] = scheme;
        }
        else
        {
            _schemes[string.Empty] = scheme;
        }

        return this;
    }

    public WebhookVerificationScheme? GetScheme(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _schemes.GetValueOrDefault(name);
    }
}

/// <summary>
/// Validates <see cref="KernWebhookOptions"/> and aggregates all startup configuration problems at once (Rule 10).
/// </summary>
public static partial class KernWebhookValidator
{
    [GeneratedRegex(@"\A[a-z][a-z0-9:._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex QueueNamePattern();

    public static IReadOnlyList<string> CollectErrors(KernWebhookOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        List<string> errors = [];

        if (options.PostgresConnectionString is not null && string.IsNullOrWhiteSpace(options.PostgresConnectionString))
        {
            errors.Add("Webhook PostgresConnectionString must not be empty or whitespace when specified.");
        }

        if (options.MaxPayloadBytes <= 0 || options.MaxPayloadBytes > WebhookDefaults.AbsoluteMaxPayloadBytes)
        {
            errors.Add($"Webhook MaxPayloadBytes must be between 1 and {WebhookDefaults.AbsoluteMaxPayloadBytes} bytes.");
        }

        if (options.MaxAttempts < 1 || options.MaxAttempts > WebhookDefaults.AbsoluteMaxAttempts)
        {
            errors.Add($"Webhook MaxAttempts must be between 1 and {WebhookDefaults.AbsoluteMaxAttempts}.");
        }

        if (options.InitialBackoff <= TimeSpan.Zero || options.InitialBackoff > TimeSpan.FromDays(1))
        {
            errors.Add("Webhook InitialBackoff must be greater than zero and at most 1 day.");
        }

        if (options.MaxBackoff <= TimeSpan.Zero || options.MaxBackoff > TimeSpan.FromDays(7))
        {
            errors.Add("Webhook MaxBackoff must be greater than zero and at most 7 days.");
        }

        if (options.InitialBackoff > TimeSpan.Zero && options.MaxBackoff > TimeSpan.Zero && options.InitialBackoff > options.MaxBackoff)
        {
            errors.Add("Webhook InitialBackoff must not exceed MaxBackoff.");
        }

        if (options.AutoDisableThreshold < 1 || options.AutoDisableThreshold > WebhookDefaults.AbsoluteMaxAutoDisableThreshold)
        {
            errors.Add($"Webhook AutoDisableThreshold must be between 1 and {WebhookDefaults.AbsoluteMaxAutoDisableThreshold}.");
        }

        if (options.RequestTimeout <= TimeSpan.Zero || options.RequestTimeout > WebhookDefaults.MaxRequestTimeout)
        {
            errors.Add($"Webhook RequestTimeout must be greater than zero and at most {WebhookDefaults.MaxRequestTimeout.TotalSeconds:F0} seconds.");
        }

        if (options.Queue is not null && (string.IsNullOrWhiteSpace(options.Queue) || !QueueNamePattern().IsMatch(options.Queue)))
        {
            errors.Add($"Webhook Queue '{options.Queue}' must match '^[a-z][a-z0-9:._-]*$'.");
        }

        foreach (KeyValuePair<string, WebhookVerificationScheme> entry in options.Schemes)
        {
            ValidateScheme(entry.Key, entry.Value, errors);
        }

        return errors;
    }

    public static void Validate(KernWebhookOptions options)
    {
        IReadOnlyList<string> errors = CollectErrors(options);
        if (errors.Count > 0)
        {
            throw new KernStartupException(errors);
        }
    }

    private static void ValidateScheme(string key, WebhookVerificationScheme scheme, List<string> errors)
    {
        string label = string.IsNullOrWhiteSpace(key) ? "<unnamed>" : key;

        if (!WebhookValidation.IsValidSchemeName(key))
        {
            errors.Add($"Webhook verification scheme name '{label}' must match '^[A-Za-z0-9][A-Za-z0-9._-]{{0,63}}$'.");
        }

        if (!WebhookValidation.IsValidHeaderName(scheme.SignatureHeaderName))
        {
            errors.Add($"Webhook scheme '{label}' SignatureHeaderName '{scheme.SignatureHeaderName}' is not a valid HTTP header name.");
        }

        if (scheme.Format == WebhookSignatureFormat.HexWithSeparateTimestamp)
        {
            if (string.IsNullOrWhiteSpace(scheme.TimestampHeaderName) || !WebhookValidation.IsValidHeaderName(scheme.TimestampHeaderName))
            {
                errors.Add($"Webhook scheme '{label}' requires a valid TimestampHeaderName when Format is HexWithSeparateTimestamp.");
            }
        }
        else if (scheme.TimestampHeaderName is not null && !WebhookValidation.IsValidHeaderName(scheme.TimestampHeaderName))
        {
            errors.Add($"Webhook scheme '{label}' TimestampHeaderName '{scheme.TimestampHeaderName}' is not a valid HTTP header name.");
        }

        if (scheme.DeliveryIdHeaderName is not null && !WebhookValidation.IsValidHeaderName(scheme.DeliveryIdHeaderName))
        {
            errors.Add($"Webhook scheme '{label}' DeliveryIdHeaderName '{scheme.DeliveryIdHeaderName}' is not a valid HTTP header name.");
        }

        if (!Enum.IsDefined(scheme.Format))
        {
            errors.Add($"Webhook scheme '{label}' specifies an unsupported signature format '{scheme.Format}'.");
        }

        bool hasStaticSecret = !string.IsNullOrWhiteSpace(scheme.Secret);
        if (!hasStaticSecret && scheme.SecretResolver is null)
        {
            errors.Add($"Webhook scheme '{label}' must configure Secret or SecretResolver.");
        }

        if (hasStaticSecret && !WebhookValidation.TryValidateSecret(scheme.Secret, out string? secretError))
        {
            errors.Add($"Webhook scheme '{label}': {secretError}");
        }

        if (scheme.PreviousSecret is not null && !WebhookValidation.TryValidateSecret(scheme.PreviousSecret, out string? prevError))
        {
            errors.Add($"Webhook scheme '{label}' PreviousSecret: {prevError}");
        }

        if (scheme.TimestampTolerance <= TimeSpan.Zero || scheme.TimestampTolerance > WebhookDefaults.MaxTimestampTolerance)
        {
            errors.Add($"Webhook scheme '{label}' TimestampTolerance must be greater than zero and at most {WebhookDefaults.MaxTimestampTolerance.TotalMinutes:F0} minutes.");
        }

        if (scheme.ReplayTtl <= TimeSpan.Zero || scheme.ReplayTtl > WebhookDefaults.MaxReplayTtl)
        {
            errors.Add($"Webhook scheme '{label}' ReplayTtl must be greater than zero and at most {WebhookDefaults.MaxReplayTtl.TotalDays:F0} days.");
        }

        if (scheme.MaxRequestBodyBytes <= 0 || scheme.MaxRequestBodyBytes > WebhookDefaults.AbsoluteMaxRequestBodyBytes)
        {
            errors.Add($"Webhook scheme '{label}' MaxRequestBodyBytes must be between 1 and {WebhookDefaults.AbsoluteMaxRequestBodyBytes} bytes.");
        }
    }
}
