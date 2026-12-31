using Kern.Core.Notifications;

namespace Kern.Mail.Notifications;

/// <summary>
/// Built-in <c>mail</c> notification channel composing <see cref="IKernMailer"/> and
/// <see cref="NotificationEmailTemplate"/> (rendered via Blazor SSR <c>HtmlRenderer</c>).
/// </summary>
public sealed class MailNotificationChannel : INotificationChannel
{
    private readonly IKernMailer _mailer;

    public MailNotificationChannel(IKernMailer mailer)
    {
        ArgumentNullException.ThrowIfNull(mailer);
        _mailer = mailer;
    }

    public string Name => KernNotificationDefaults.MailChannel;

    public async Task SendAsync(NotificationEnvelope envelope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        if (string.IsNullOrWhiteSpace(envelope.Recipient.Email))
        {
            throw new InvalidOperationException(
                "Notification recipient must include an email address for the 'mail' channel.");
        }

        string safeSubject = envelope.Title
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();

        KernMailTemplateMessage message = new()
        {
            To = [new KernMailAddress(envelope.Recipient.Email, envelope.Recipient.DisplayName)],
            Subject = safeSubject,
        };

        Dictionary<string, object?> parameters = new(StringComparer.Ordinal)
        {
            ["Title"] = envelope.Title,
            ["Body"] = envelope.Body,
            ["Href"] = envelope.Href,
            ["RecipientName"] = envelope.Recipient.DisplayName,
        };

        _ = await _mailer.SendTemplateNowAsync<NotificationEmailTemplate>(
            message,
            parameters,
            cancellationToken);
    }
}
