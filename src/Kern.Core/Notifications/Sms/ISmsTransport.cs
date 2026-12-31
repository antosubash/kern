namespace Kern.Core.Notifications.Sms;

/// <summary>
/// Pluggable SMS delivery transport (for example, <c>in-memory</c> or <c>http-api</c>).
/// Implementations must be stateless or thread-safe across concurrent requests and workers.
/// </summary>
public interface ISmsTransport
{
    string Name { get; }

    Task<SmsSendResult> SendAsync(SmsMessage message, CancellationToken cancellationToken = default);
}
