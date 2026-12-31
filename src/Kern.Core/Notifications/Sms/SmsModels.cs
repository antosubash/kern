namespace Kern.Core.Notifications.Sms;

/// <summary>
/// Outbound SMS payload validated for E.164 addressing and body length before transport delivery.
/// Never log <see cref="To"/>, <see cref="From"/>, or <see cref="Body"/> in telemetry (Rule 14).
/// </summary>
public sealed record SmsMessage(
    string To,
    string Body,
    string? From = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>
/// Result returned by an <see cref="ISmsTransport"/> after accepting an SMS message for delivery.
/// </summary>
public sealed record SmsSendResult(
    string MessageId,
    string Provider);
