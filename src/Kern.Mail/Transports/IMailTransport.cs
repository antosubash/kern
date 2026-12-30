namespace Kern.Mail;

/// <summary>
/// Driver interface for transactional email delivery transports (SMTP, HTTP API, or in-memory test fake).
/// </summary>
public interface IMailTransport
{
    string TransportName { get; }

    Task<MailSendResult> SendAsync(KernMailMessage message, CancellationToken cancellationToken = default);
}
