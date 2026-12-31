using Microsoft.Extensions.Logging;

namespace Kern.Core.Notifications.Sms;

/// <summary>
/// Built-in <c>sms</c> <see cref="INotificationChannel"/> that resolves E.164 recipient numbers,
/// validates message length, delegates delivery to <see cref="ISmsTransport"/>, and emits redacted logs (Rule 14).
/// </summary>
public sealed partial class SmsNotificationChannel : INotificationChannel
{
    public const string ChannelName = "sms";
    public const string ToDataKey = "sms.to";
    public const string BodyDataKey = "sms.body";
    public const string FromDataKey = "sms.from";

    private readonly ISmsTransport _transport;
    private readonly KernSmsOptions _options;
    private readonly ILogger<SmsNotificationChannel> _logger;

    public SmsNotificationChannel(
        ISmsTransport transport,
        KernSmsOptions options,
        ILogger<SmsNotificationChannel> logger)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _transport = transport;
        _options = options;
        _logger = logger;
    }

    public string Name => ChannelName;

    public async Task SendAsync(NotificationEnvelope envelope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        string to = ResolveRecipientPhone(envelope);
        string body = ResolveMessageBody(envelope);
        string? from = ResolveSenderPhone(envelope);

        Dictionary<string, string> metadata = new(2, StringComparer.Ordinal)
        {
            ["notification_id"] = envelope.NotificationId.ToString("D"),
            ["notification_type"] = envelope.Type,
        };

        SmsMessage normalized = KernSmsValidator.ValidateAndNormalizeMessage(
            new SmsMessage(to, body, from, metadata),
            _options);

        SmsSendResult result = await _transport.SendAsync(normalized, cancellationToken);
        string recipientHash = KernSmsValidator.ComputePhoneHash(normalized.To);
        LogSmsDelivered(_logger, result.Provider, result.MessageId, recipientHash);
    }

    private static string ResolveRecipientPhone(NotificationEnvelope envelope)
    {
        if (envelope.Data is not null && envelope.Data.TryGetValue(ToDataKey, out string? dataTo))
        {
            string trimmedDataTo = dataTo?.Trim() ?? string.Empty;
            if (!KernSmsValidator.IsValidE164(trimmedDataTo))
            {
                throw new ArgumentException(
                    "SMS notification Data['sms.to'] must be a valid E.164 phone number.",
                    nameof(envelope));
            }

            return trimmedDataTo;
        }

        string recipientId = envelope.Recipient?.UserId?.Trim() ?? string.Empty;
        if (KernSmsValidator.IsValidE164(recipientId))
        {
            return recipientId;
        }

        throw new ArgumentException(
            "SMS notification requires a valid E.164 phone number in Data['sms.to'] or Recipient.UserId.",
            nameof(envelope));
    }

    private static string ResolveMessageBody(NotificationEnvelope envelope)
    {
        if (envelope.Data is not null &&
            envelope.Data.TryGetValue(BodyDataKey, out string? dataBody) &&
            !string.IsNullOrWhiteSpace(dataBody))
        {
            return dataBody;
        }

        return envelope.Body;
    }

    private static string? ResolveSenderPhone(NotificationEnvelope envelope)
    {
        if (envelope.Data is not null &&
            envelope.Data.TryGetValue(FromDataKey, out string? dataFrom) &&
            !string.IsNullOrWhiteSpace(dataFrom))
        {
            return dataFrom.Trim();
        }

        return null;
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "SMS notification delivered via provider {Provider} with message id {MessageId} for recipient hash {RecipientHash}.")]
    private static partial void LogSmsDelivered(ILogger logger, string provider, string messageId, string recipientHash);
}
