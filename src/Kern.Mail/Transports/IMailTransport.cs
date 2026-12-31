namespace Kern.Mail;

/// <summary>
/// Driver interface for transactional email delivery transports (SMTP, HTTP API, or in-memory test fake).
/// </summary>
public interface IMailTransport
{
    string TransportName { get; }

    Task<MailSendResult> SendAsync(KernMailMessage message, CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies transport reachability without sending email or exposing credentials (Rule 14).
    /// </summary>
    Task CheckHealthAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}
