using MailKit.Net.Smtp;

namespace Kern.Mail;

public enum KernSmtpSecurity
{
    StartTls = 0,
    SslOnConnect = 1,
    Auto = 2,
    None = 3,
}

public enum KernHttpMailProvider
{
    Generic = 0,
    Resend = 1,
    Postmark = 2,
}

public sealed class KernMailOptions
{
    private static readonly TimeSpan[] _defaultBackoff =
    [
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(60),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
    ];

    /// <summary>
    /// Default sender used whenever a <see cref="KernMailMessage"/> does not specify <see cref="KernMailMessage.From"/>.
    /// </summary>
    public KernMailAddress? DefaultFrom { get; set; }

    /// <summary>
    /// Queue name used by <see cref="SendMailJob"/> when dispatching mail through <c>Kern.Jobs</c>.
    /// </summary>
    public string QueueName { get; set; } = "default";

    /// <summary>
    /// Maximum delivery attempts for queued mail jobs before moving to the dead-letter list.
    /// </summary>
    public int MaxAttempts { get; set; } = 5;

    /// <summary>
    /// Retry backoff schedule for failed queued mail deliveries.
    /// </summary>
    public IReadOnlyList<TimeSpan> Backoff { get; set; } = _defaultBackoff;

    /// <summary>
    /// Optional per-attempt timeout for queued mail jobs.
    /// </summary>
    public TimeSpan? JobTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public int MaxRecipientsPerMessage { get; set; } = 50;

    public int MaxSubjectLength { get; set; } = 998;

    public int MaxBodyBytes { get; set; } = 2 * 1024 * 1024;

    public int MaxAttachments { get; set; } = 10;

    public int MaxAttachmentBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>
    /// SMTP transport configuration powered by MailKit. Mutually exclusive with <see cref="HttpApi"/> and <see cref="TransportFactory"/>.
    /// </summary>
    public KernSmtpOptions? Smtp { get; set; }

    /// <summary>
    /// HTTP API transport configuration powered by <c>IHttpClientFactory</c>. Mutually exclusive with <see cref="Smtp"/> and <see cref="TransportFactory"/>.
    /// </summary>
    public KernHttpMailOptions? HttpApi { get; set; }

    /// <summary>
    /// Custom <see cref="IMailTransport"/> factory. Mutually exclusive with <see cref="Smtp"/> and <see cref="HttpApi"/>.
    /// </summary>
    public Func<IServiceProvider, IMailTransport>? TransportFactory { get; set; }

    /// <summary>
    /// Registers the <c>kern_mail</c> readiness health check when true (default).
    /// </summary>
    public bool RegisterHealthCheck { get; set; } = true;

    public KernMailOptions UseSmtp(Action<KernSmtpOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        KernSmtpOptions smtp = Smtp ?? new KernSmtpOptions();
        configure(smtp);
        Smtp = smtp;
        return this;
    }

    public KernMailOptions UseHttpApi(Action<KernHttpMailOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        KernHttpMailOptions http = HttpApi ?? new KernHttpMailOptions();
        configure(http);
        HttpApi = http;
        return this;
    }

    public KernMailOptions UseResend(string apiKey, Uri? endpoint = null)
    {
        HttpApi = new KernHttpMailOptions
        {
            Provider = KernHttpMailProvider.Resend,
            Endpoint = endpoint ?? new Uri("https://api.resend.com/emails"),
            ApiKey = apiKey,
            AuthHeaderName = "Authorization",
            AuthHeaderPrefix = "Bearer",
        };
        return this;
    }

    public KernMailOptions UsePostmark(string serverToken, Uri? endpoint = null)
    {
        HttpApi = new KernHttpMailOptions
        {
            Provider = KernHttpMailProvider.Postmark,
            Endpoint = endpoint ?? new Uri("https://api.postmarkapp.com/email"),
            ApiKey = serverToken,
            AuthHeaderName = "X-Postmark-Server-Token",
            AuthHeaderPrefix = null,
        };
        return this;
    }
}

public sealed class KernSmtpOptions
{
    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 587;

    public string? Username { get; set; }

    public string? Password { get; set; }

    public KernSmtpSecurity Security { get; set; } = KernSmtpSecurity.StartTls;

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Optional MailKit <see cref="ISmtpClient"/> factory override (primarily for testing).
    /// </summary>
    public Func<ISmtpClient>? ClientFactory { get; set; }
}

public sealed class KernHttpMailOptions
{
    public const string DefaultHttpClientName = "Kern.Mail.HttpApi";

    public KernHttpMailProvider Provider { get; set; } = KernHttpMailProvider.Generic;

    public Uri? Endpoint { get; set; }

    public string? ApiKey { get; set; }

    public string AuthHeaderName { get; set; } = "Authorization";

    public string? AuthHeaderPrefix { get; set; } = "Bearer";

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    public string HttpClientName { get; set; } = DefaultHttpClientName;
}
