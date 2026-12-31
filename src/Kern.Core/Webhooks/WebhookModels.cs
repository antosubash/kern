namespace Kern.Core.Webhooks;

/// <summary>
/// Shared defaults, header names, and safety limits for incoming webhook verification
/// and durable outgoing webhook delivery.
/// </summary>
public static class WebhookDefaults
{
    public const string SignatureHeaderName = "X-Kern-Signature";
    public const string TimestampHeaderName = "X-Kern-Timestamp";
    public const string DeliveryIdHeaderName = "X-Kern-Delivery-Id";
    public const string EventHeaderName = "X-Kern-Event";
    public const string HttpClientName = "kern-webhooks";
    public const string DataProtectionPurpose = "Kern.Webhooks.EndpointSecret.v1";
    public const string OutboxKind = "webhook";

    public const int MaxUrlLength = 2048;
    public const int MaxEventNameLength = 128;
    public const int MaxSecretLength = 512;
    public const int MaxDeliveryIdLength = 255;
    public const int MaxErrorTypeLength = 128;
    public const int MaxEventTypesPerEndpoint = 64;
    public const int TelemetryHashPrefixLength = 16;

    public const long DefaultMaxRequestBodyBytes = 1_048_576;
    public const long AbsoluteMaxRequestBodyBytes = 16_777_216;
    public const int DefaultMaxPayloadBytes = 262_144;
    public const int AbsoluteMaxPayloadBytes = 4_194_304;
    public const int DefaultMaxAttempts = 6;
    public const int AbsoluteMaxAttempts = 20;
    public const int DefaultAutoDisableThreshold = 10;
    public const int AbsoluteMaxAutoDisableThreshold = 1000;

    public static readonly TimeSpan DefaultTimestampTolerance = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MaxTimestampTolerance = TimeSpan.FromHours(1);
    public static readonly TimeSpan DefaultReplayTtl = TimeSpan.FromHours(24);
    public static readonly TimeSpan MaxReplayTtl = TimeSpan.FromDays(7);
    public static readonly TimeSpan DefaultInitialBackoff = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultMaxBackoff = TimeSpan.FromHours(1);
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MaxRequestTimeout = TimeSpan.FromSeconds(60);
}

/// <summary>
/// Format used to encode incoming webhook HMAC-SHA256 signatures.
/// </summary>
public enum WebhookSignatureFormat
{
    /// <summary>
    /// Combined header value in the form <c>t=&lt;unix-seconds&gt;,v1=&lt;hex-hmac&gt;</c>
    /// (supports multiple <c>v1</c> signatures for secret rotation).
    /// </summary>
    TimestampedV1 = 0,

    /// <summary>
    /// Signature header containing <c>&lt;hex-hmac&gt;</c> or <c>sha256=&lt;hex-hmac&gt;</c>,
    /// paired with a separate timestamp header configured via <see cref="WebhookVerificationScheme.TimestampHeaderName"/>.
    /// </summary>
    HexWithSeparateTimestamp = 1,
}

/// <summary>
/// Lifecycle status of an outgoing webhook delivery record.
/// </summary>
public enum WebhookDeliveryStatus
{
    Pending = 0,
    Delivered = 1,
    Retrying = 2,
    Failed = 3,
    Disabled = 4,
}

#pragma warning disable CA1054, CA1056 // Endpoint URLs are accepted as strings for strict validation and JSON/SQL text serialization.
/// <summary>
/// Input contract for registering an outgoing webhook endpoint.
/// Omits the plaintext secret from <see cref="ToString"/> (Rule 14).
/// </summary>
public sealed record WebhookEndpointRegistration(
    string Url,
    string Secret,
    IReadOnlyList<string> EventTypes,
    Guid? Id = null,
    bool Enabled = true)
{
    public override string ToString() =>
        $"WebhookEndpointRegistration {{ Url = {WebhookValidation.RedactUrl(Url)}, EventTypeCount = {EventTypes?.Count ?? 0}, Enabled = {Enabled} }}";
}

/// <summary>
/// Publicly inspectable outgoing webhook endpoint metadata. Never carries signing secrets (Rule 14).
/// </summary>
public sealed record WebhookEndpointRecord(
    Guid Id,
    string Url,
    IReadOnlyList<string> EventTypes,
    bool Enabled,
    int ConsecutiveFailures,
    DateTimeOffset? DisabledAt,
    string? DisabledReason,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public override string ToString() =>
        $"WebhookEndpointRecord {{ Id = {Id:D}, Url = {WebhookValidation.RedactUrl(Url)}, Enabled = {Enabled}, ConsecutiveFailures = {ConsecutiveFailures} }}";
}
#pragma warning restore CA1054, CA1056

/// <summary>
/// Internal endpoint record paired with its decrypted signing secret, loaded only inside the delivery worker.
/// Omits the secret and URL query string from <see cref="ToString"/> (Rule 14).
/// </summary>
public sealed record WebhookEndpointWithSecret(
    WebhookEndpointRecord Endpoint,
    string Secret)
{
    public override string ToString() =>
        $"WebhookEndpointWithSecret {{ EndpointId = {Endpoint.Id:D}, Url = {WebhookValidation.RedactUrl(Endpoint.Url)}, Enabled = {Endpoint.Enabled} }}";
}

/// <summary>
/// Durable outgoing webhook delivery attempt summary.
/// Never stores raw payloads, signing secrets, or remote response bodies (Rule 14).
/// </summary>
public sealed record WebhookDeliveryRecord(
    Guid Id,
    Guid EndpointId,
    string EventType,
    WebhookDeliveryStatus Status,
    int Attempts,
    int MaxAttempts,
    int? LastStatusCode,
    double? LastLatencyMs,
    string? LastErrorType,
    DateTimeOffset? NextAttemptAt,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public override string ToString() =>
        $"WebhookDeliveryRecord {{ Id = {Id:D}, EndpointId = {EndpointId:D}, EventType = {EventType}, Status = {Status}, Attempts = {Attempts}/{MaxAttempts}, LastStatusCode = {LastStatusCode} }}";
}

/// <summary>
/// Metadata required to create a pending outgoing webhook delivery row.
/// Never stores the payload or signing secret (Rule 14).
/// </summary>
public sealed record WebhookDeliveryWorkItem(
    Guid DeliveryId,
    Guid EndpointId,
    string EventType,
    int MaxAttempts);

/// <summary>
/// Outcome of a single HTTP delivery attempt recorded against a delivery row and its endpoint.
/// </summary>
public sealed record WebhookDeliveryAttemptResult(
    int? StatusCode,
    double LatencyMs,
    bool Succeeded,
    string? ErrorType,
    bool DisableEndpointImmediately = false);

/// <summary>
/// Summary returned after fanning out an outgoing webhook event to matching endpoints.
/// </summary>
public sealed record WebhookDispatchResult(
    Guid EventId,
    int MatchedEndpoints,
    IReadOnlyList<Guid> DeliveryIds);
