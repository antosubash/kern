namespace Kern.Core.Notifications.Sms;

/// <summary>
/// Configuration options for the Kern SMS notification channel and transport layer.
/// </summary>
public sealed class KernSmsOptions
{
    public const string InMemoryDriver = "in-memory";
    public const string HttpApiDriver = "http-api";

    /// <summary>
    /// SMS transport driver. Supported values: <c>in-memory</c> (default) and <c>http-api</c>.
    /// Unknown drivers are rejected loudly at startup (Rule 11).
    /// </summary>
    public string Driver { get; set; } = InMemoryDriver;

    /// <summary>
    /// Optional default E.164 sender phone number applied when <see cref="SmsMessage.From"/> is not specified.
    /// </summary>
    public string? DefaultFrom { get; set; }

    /// <summary>
    /// Absolute HTTPS endpoint URL required when <see cref="Driver"/> is <c>http-api</c>.
    /// </summary>
    public Uri? HttpEndpoint { get; set; }

    /// <summary>
    /// Secret API key or bearer token required when <see cref="Driver"/> is <c>http-api</c>.
    /// Never logged or echoed in error messages (Rule 14).
    /// </summary>
    public string? HttpApiKey { get; set; }

    /// <summary>
    /// HTTP header name carrying the transport credential (defaults to <c>Authorization</c>).
    /// </summary>
    public string HttpAuthHeader { get; set; } = "Authorization";

    /// <summary>
    /// Optional HTTP authorization scheme prefix (defaults to <c>Bearer</c>). Set to <see langword="null"/> or empty
    /// to send <see cref="HttpApiKey"/> directly without a scheme prefix.
    /// </summary>
    public string? HttpAuthScheme { get; set; } = "Bearer";

    /// <summary>
    /// Per-request HTTP timeout for the <c>http-api</c> driver (defaults to 15 seconds).
    /// </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Maximum allowed SMS body length in characters (defaults to 1600).
    /// </summary>
    public int MaxBodyLength { get; set; } = 1600;
}
