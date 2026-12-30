using System.Diagnostics;
using Kern.Core.Diagnostics;
using Kern.Jobs;
using Microsoft.Extensions.Logging;

namespace Kern.Mail;

/// <summary>
/// Durable background job payload dispatched via <c>Kern.Jobs</c> for multi-node transactional email delivery.
/// </summary>
public sealed record SendMailJob(KernMailMessage Message) : IKernJob;

public sealed partial class SendMailJobHandler : IKernJobHandler<SendMailJob>
{
    public const string JobName = "kern.mail.send";

    private readonly IMailTransport _transport;
    private readonly KernMailOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SendMailJobHandler> _logger;

    public SendMailJobHandler(
        IMailTransport transport,
        KernMailOptions options,
        ILogger<SendMailJobHandler> logger,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _transport = transport;
        _options = options;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task HandleAsync(SendMailJob job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);

        KernMailMessage normalized = KernMailValidator.ValidateAndNormalizeMessage(job.Message, _options);
        int recipientCount = normalized.To.Count + normalized.Cc.Count + normalized.Bcc.Count;

        using Activity? activity = KernDiagnostics.MailSource.StartActivity("kern.mail.send", ActivityKind.Client);
        activity?.SetTag("kern.mail.transport", _transport.TransportName);
        activity?.SetTag("kern.mail.mode", "queued");

        long started = _timeProvider.GetTimestamp();
        try
        {
            _ = await _transport.SendAsync(normalized, cancellationToken);
            double elapsedMs = _timeProvider.GetElapsedTime(started).TotalMilliseconds;

            TagList tags = new()
            {
                { "kern.mail.transport", _transport.TransportName },
                { "kern.mail.mode", "queued" },
                { "kern.mail.outcome", "ok" },
            };
            KernDiagnostics.MailSent.Add(1, tags);
            KernDiagnostics.MailDurationMs.Record(elapsedMs, tags);
            activity?.SetStatus(ActivityStatusCode.Ok);
            LogMailDelivered(_logger, _transport.TransportName, recipientCount);
        }
        catch (Exception)
        {
            double elapsedMs = _timeProvider.GetElapsedTime(started).TotalMilliseconds;

            TagList tags = new()
            {
                { "kern.mail.transport", _transport.TransportName },
                { "kern.mail.mode", "queued" },
                { "kern.mail.outcome", "error" },
            };
            KernDiagnostics.MailSent.Add(1, tags);
            KernDiagnostics.MailDurationMs.Record(elapsedMs, tags);
            // Never record exception messages on telemetry spans (may contain addresses or server details — Rule 14).
            activity?.SetStatus(ActivityStatusCode.Error);
            LogMailFailed(_logger, _transport.TransportName, recipientCount);
            throw;
        }
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Delivered queued email via transport {TransportName} to {RecipientCount} recipient(s).")]
    private static partial void LogMailDelivered(ILogger logger, string transportName, int recipientCount);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Queued email delivery failed via transport {TransportName} for {RecipientCount} recipient(s).")]
    private static partial void LogMailFailed(ILogger logger, string transportName, int recipientCount);
}
