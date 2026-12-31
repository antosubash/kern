using System.Diagnostics;
using Kern.Core.Diagnostics;
using Kern.Core.Notifications;
using Microsoft.Extensions.Logging;

namespace Kern.Jobs.Notifications;

/// <summary>
/// Durable queue job payload delivering a single notification channel across multi-node workers.
/// </summary>
public sealed record SendNotificationJob(
    NotificationEnvelope Envelope,
    string Channel) : IKernJob
{
    public const string JobName = "kern.notification.send";
}

/// <summary>
/// Executes a queued <see cref="SendNotificationJob"/>, re-checking recipient opt-out preferences
/// right before delivery and emitting Rule 14 redacted telemetry.
/// </summary>
public sealed partial class SendNotificationJobHandler : IKernJobHandler<SendNotificationJob>
{
    private readonly IEnumerable<INotificationChannel> _channels;
    private readonly INotificationStore? _store;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SendNotificationJobHandler> _logger;

    public SendNotificationJobHandler(
        IEnumerable<INotificationChannel> channels,
        ILogger<SendNotificationJobHandler> logger,
        INotificationStore? store = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(logger);

        _channels = channels;
        _logger = logger;
        _store = store;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task HandleAsync(SendNotificationJob payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);

        string channelName = KernNotificationValidation.NormalizeChannelName(payload.Channel);
        string recipientHash = KernNotificationValidation.ComputeRecipientHash(payload.Envelope.Recipient.UserId);

        if (_store is not null)
        {
            await _store.EnsureSchemaAsync(cancellationToken);
            bool enabled = await _store.IsChannelEnabledAsync(
                payload.Envelope.Recipient.UserId,
                channelName,
                cancellationToken);
            if (!enabled)
            {
                RecordTelemetry(channelName, "skipped_opt_out", recipientHash, durationMs: 0, error: false);
                LogSkipped(_logger, channelName, recipientHash);
                return;
            }
        }

        INotificationChannel? channel = null;
        foreach (INotificationChannel candidate in _channels)
        {
            if (string.Equals(candidate.Name, channelName, StringComparison.Ordinal))
            {
                channel = candidate;
                break;
            }
        }

        if (channel is null)
        {
            throw new InvalidOperationException($"Notification channel '{channelName}' is not registered on this worker node.");
        }

        using Activity? activity = KernDiagnostics.NotificationsSource.StartActivity("kern.notification.deliver");
        activity?.SetTag("kern.notification.channel", channelName);
        activity?.SetTag("kern.notification.mode", "queued");
        activity?.SetTag("kern.notification.recipient_hash", recipientHash);

        long started = _timeProvider.GetTimestamp();
        try
        {
            await channel.SendAsync(payload.Envelope, cancellationToken);
            double elapsedMs = _timeProvider.GetElapsedTime(started).TotalMilliseconds;
            RecordTelemetry(channelName, "ok", recipientHash, elapsedMs, error: false);
            activity?.SetStatus(ActivityStatusCode.Ok);
            LogDelivered(_logger, channelName, recipientHash);
        }
        catch (Exception)
        {
            double elapsedMs = _timeProvider.GetElapsedTime(started).TotalMilliseconds;
            RecordTelemetry(channelName, "error", recipientHash, elapsedMs, error: true);
            activity?.SetStatus(ActivityStatusCode.Error);
            LogFailed(_logger, channelName, recipientHash);
            throw;
        }
    }

    private static void RecordTelemetry(
        string channelName,
        string outcome,
        string recipientHash,
        double durationMs,
        bool error)
    {
        TagList tags = new()
        {
            { "kern.notification.channel", channelName },
            { "kern.notification.mode", "queued" },
            { "kern.notification.outcome", outcome },
            { "kern.notification.recipient_hash", recipientHash },
        };
        KernDiagnostics.NotificationsSent.Add(1, tags);
        if (durationMs > 0 || error)
        {
            KernDiagnostics.NotificationDurationMs.Record(durationMs, tags);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Queued notification channel {Channel} delivered for recipient hash {RecipientHash}.")]
    private static partial void LogDelivered(ILogger logger, string channel, string recipientHash);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Queued notification channel {Channel} skipped due to opt-out for recipient hash {RecipientHash}.")]
    private static partial void LogSkipped(ILogger logger, string channel, string recipientHash);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Queued notification channel {Channel} failed for recipient hash {RecipientHash}.")]
    private static partial void LogFailed(ILogger logger, string channel, string recipientHash);
}
