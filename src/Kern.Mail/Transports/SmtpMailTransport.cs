using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace Kern.Mail.Transports;

/// <summary>
/// Production SMTP <see cref="IMailTransport"/> built directly on MailKit (<see cref="SmtpClient"/> and <see cref="MimeMessage"/>).
/// </summary>
public sealed class SmtpMailTransport : IMailTransport
{
    private readonly KernMailOptions _options;
    private readonly KernSmtpOptions _smtp;
    private readonly TimeProvider _timeProvider;
    private readonly Func<ISmtpClient> _clientFactory;

    public SmtpMailTransport(KernMailOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Smtp is null)
        {
            throw new ArgumentException("KernMailOptions.Smtp must be configured to use SmtpMailTransport.", nameof(options));
        }

        _options = options;
        _smtp = options.Smtp;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _clientFactory = _smtp.ClientFactory ?? (static () => new SmtpClient());
    }

    public string TransportName => "smtp";

    public async Task<MailSendResult> SendAsync(KernMailMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernMailMessage normalized = KernMailValidator.ValidateAndNormalizeMessage(message, _options);
        using MimeMessage mime = BuildMimeMessage(normalized);

        using ISmtpClient client = _clientFactory();
        client.Timeout = (int)Math.Clamp(_smtp.Timeout.TotalMilliseconds, 1000, int.MaxValue);

        await client.ConnectAsync(_smtp.Host, _smtp.Port, ResolveSocketOptions(), cancellationToken);
        try
        {
            if (!string.IsNullOrWhiteSpace(_smtp.Username) && !string.IsNullOrEmpty(_smtp.Password))
            {
                await client.AuthenticateAsync(_smtp.Username, _smtp.Password, cancellationToken);
            }

            _ = await client.SendAsync(new MailKit.SendRequest(mime), cancellationToken);
        }
        finally
        {
            await DisconnectSafelyAsync(client, cancellationToken);
        }

        return new MailSendResult(mime.MessageId, TransportName, _timeProvider.GetUtcNow());
    }

    public async Task CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        TimeSpan probeTimeout = _smtp.Timeout < TimeSpan.FromSeconds(5)
            ? _smtp.Timeout
            : TimeSpan.FromSeconds(5);
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(probeTimeout);

        using ISmtpClient client = _clientFactory();
        client.Timeout = (int)Math.Clamp(probeTimeout.TotalMilliseconds, 1000, 5000);

        try
        {
            await client.ConnectAsync(_smtp.Host, _smtp.Port, ResolveSocketOptions(), timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException($"Mail SMTP transport '{TransportName}' health check timed out.");
        }
        finally
        {
            await DisconnectSafelyAsync(client, cancellationToken);
        }
    }

    private SecureSocketOptions ResolveSocketOptions() => _smtp.Security switch
    {
        KernSmtpSecurity.StartTls => SecureSocketOptions.StartTls,
        KernSmtpSecurity.SslOnConnect => SecureSocketOptions.SslOnConnect,
        KernSmtpSecurity.Auto => SecureSocketOptions.Auto,
        KernSmtpSecurity.None => SecureSocketOptions.None,
        _ => SecureSocketOptions.StartTls,
    };

    private static async Task DisconnectSafelyAsync(ISmtpClient client, CancellationToken cancellationToken)
    {
        if (!client.IsConnected)
        {
            return;
        }

        using CancellationTokenSource disconnectCts = new(TimeSpan.FromSeconds(5));
        try
        {
            await client.DisconnectAsync(quit: true, disconnectCts.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Best-effort disconnect when the caller already cancelled the operation.
        }
    }

    internal static MimeMessage BuildMimeMessage(KernMailMessage message)
    {
        MimeMessage mime = new();
        mime.From.Add(ToMailboxAddress(message.From!));

        foreach (KernMailAddress recipient in message.To)
        {
            mime.To.Add(ToMailboxAddress(recipient));
        }

        foreach (KernMailAddress recipient in message.Cc)
        {
            mime.Cc.Add(ToMailboxAddress(recipient));
        }

        foreach (KernMailAddress recipient in message.Bcc)
        {
            mime.Bcc.Add(ToMailboxAddress(recipient));
        }

        if (message.ReplyTo is not null)
        {
            mime.ReplyTo.Add(ToMailboxAddress(message.ReplyTo));
        }

        mime.Subject = message.Subject;

        if (message.Headers is not null)
        {
            foreach (KeyValuePair<string, string> header in message.Headers)
            {
                mime.Headers.Add(header.Key, header.Value);
            }
        }

        BodyBuilder bodyBuilder = new();
        if (!string.IsNullOrWhiteSpace(message.HtmlBody))
        {
            bodyBuilder.HtmlBody = message.HtmlBody;
        }

        if (!string.IsNullOrWhiteSpace(message.TextBody))
        {
            bodyBuilder.TextBody = message.TextBody;
        }

        if (message.Attachments is not null)
        {
            foreach (KernMailAttachment attachment in message.Attachments)
            {
                ContentType contentType = ContentType.Parse(attachment.ContentType);
                bodyBuilder.Attachments.Add(attachment.FileName, attachment.GetContentBytes(), contentType);
            }
        }

        mime.Body = bodyBuilder.ToMessageBody();
        return mime;
    }

    private static MailboxAddress ToMailboxAddress(KernMailAddress address)
        => string.IsNullOrWhiteSpace(address.DisplayName)
            ? new MailboxAddress(string.Empty, address.Address)
            : new MailboxAddress(address.DisplayName, address.Address);
}
