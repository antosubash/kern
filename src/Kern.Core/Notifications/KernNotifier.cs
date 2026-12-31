using System.Diagnostics;
using Kern.Core.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kern.Core.Notifications;

/// <summary>
/// Default <see cref="IKernNotifier"/> coordinating validation, preference checks, unknown-channel rejection,
/// durable queue dispatch (when <c>Kern.Jobs</c> is installed), and redacted telemetry (Rule 14).
/// </summary>
public sealed partial class KernNotifier : IKernNotifier
{
    private readonly INotificationStore _store;
    private readonly Dictionary<string, INotificationChannel> _channels;
    private readonly KernNotificationOptions _options;
    private readonly IServiceProvider _services;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<KernNotifier> _logger;

    public KernNotifier(
        INotificationStore store,
        IEnumerable<INotificationChannel> channels,
        KernNotificationOptions options,
        IServiceProvider services,
        ILogger<KernNotifier> logger,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(logger);

        _store = store;
        _options = options;
        _services = services;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _channels = BuildChannelMap(channels);
    }

    public Task<NotificationDispatchResult> SendAsync(
        NotificationRecipient recipient,
        INotification notification,
        KernNotificationDispatchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notification);

        NotificationEnvelope envelope = new(
            Guid.CreateVersion7(),
            recipient,
            notification.Type,
            notification.Title,
            notification.Body,
            notification.Href,
            notification.Data,
            _timeProvider.GetUtcNow().ToUniversalTime());

        return SendAsync(envelope, notification.Channels, options, cancellationToken);
    }

    public async Task<NotificationDispatchResult> SendAsync(
        NotificationEnvelope envelope,
        IReadOnlyList<string>? channels = null,
        KernNotificationDispatchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        NotificationEnvelope normalized = KernNotificationValidation.ValidateAndNormalizeEnvelope(
            envelope,
            _options,
            _timeProvider);
        IReadOnlyList<string> resolvedChannels = KernNotificationValidation.ValidateAndResolveChannels(channels, _options);
        EnsureChannelsRegisteredAndValid(resolvedChannels, normalized);

        List<string> enabledChannels = new(resolvedChannels.Count);
        List<NotificationChannelResult> results = new(resolvedChannels.Count);
        string recipientHash = KernNotificationValidation.ComputeRecipientHash(normalized.Recipient.UserId);

        await _store.EnsureSchemaAsync(cancellationToken);
        for (int index = 0; index < resolvedChannels.Count; index++)
        {
            string channelName = resolvedChannels[index];
            bool enabled = await _store.IsChannelEnabledAsync(normalized.Recipient.UserId, channelName, cancellationToken);
            if (!enabled)
            {
                RecordTelemetry(channelName, "skipped_opt_out", recipientHash, durationMs: 0, error: false);
                LogChannelSkipped(_logger, channelName, recipientHash);
                results.Add(new NotificationChannelResult(channelName, NotificationDeliveryStatus.SkippedOptOut));
                continue;
            }

            enabledChannels.Add(channelName);
        }

        if (enabledChannels.Count == 0)
        {
            return new NotificationDispatchResult(normalized.NotificationId, results);
        }

        INotificationDispatcher? dispatcher = _options.UseJobsQueue && options?.Immediate != true
            ? _services.GetService<INotificationDispatcher>()
            : null;

        if (dispatcher is not null)
        {
            IReadOnlyList<NotificationChannelResult> queued = await dispatcher.DispatchAsync(
                normalized,
                enabledChannels,
                options,
                cancellationToken);
            for (int index = 0; index < queued.Count; index++)
            {
                NotificationChannelResult item = queued[index];
                RecordTelemetry(item.Channel, "queued", recipientHash, durationMs: 0, error: false);
                results.Add(item);
            }

            return new NotificationDispatchResult(normalized.NotificationId, results);
        }

        for (int index = 0; index < enabledChannels.Count; index++)
        {
            string channelName = enabledChannels[index];
            await DeliverChannelDirectAsync(normalized, channelName, recipientHash, cancellationToken);
            results.Add(new NotificationChannelResult(channelName, NotificationDeliveryStatus.Delivered));
        }

        return new NotificationDispatchResult(normalized.NotificationId, results);
    }

    public Task<NotificationDispatchResult> SendNowAsync(
        NotificationRecipient recipient,
        INotification notification,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(notification);

        NotificationEnvelope envelope = new(
            Guid.CreateVersion7(),
            recipient,
            notification.Type,
            notification.Title,
            notification.Body,
            notification.Href,
            notification.Data,
            _timeProvider.GetUtcNow().ToUniversalTime());

        return SendNowAsync(envelope, notification.Channels, cancellationToken);
    }

    public Task<NotificationDispatchResult> SendNowAsync(
        NotificationEnvelope envelope,
        IReadOnlyList<string>? channels = null,
        CancellationToken cancellationToken = default) =>
        SendAsync(
            envelope,
            channels,
            new KernNotificationDispatchOptions { Immediate = true },
            cancellationToken);

    private async Task DeliverChannelDirectAsync(
        NotificationEnvelope envelope,
        string channelName,
        string recipientHash,
        CancellationToken cancellationToken)
    {
        INotificationChannel channel = _channels[channelName];
        using Activity? activity = KernDiagnostics.NotificationsSource.StartActivity("kern.notification.deliver");
        activity?.SetTag("kern.notification.channel", channelName);
        activity?.SetTag("kern.notification.recipient_hash", recipientHash);

        long started = _timeProvider.GetTimestamp();
        try
        {
            await channel.SendAsync(envelope, cancellationToken);
            double elapsedMs = _timeProvider.GetElapsedTime(started).TotalMilliseconds;
            RecordTelemetry(channelName, "ok", recipientHash, elapsedMs, error: false);
            activity?.SetStatus(ActivityStatusCode.Ok);
            LogChannelDelivered(_logger, channelName, recipientHash);
        }
        catch (Exception)
        {
            double elapsedMs = _timeProvider.GetElapsedTime(started).TotalMilliseconds;
            RecordTelemetry(channelName, "error", recipientHash, elapsedMs, error: true);
            activity?.SetStatus(ActivityStatusCode.Error);
            LogChannelFailed(_logger, channelName, recipientHash);
            throw;
        }
    }

    private void EnsureChannelsRegisteredAndValid(
        IReadOnlyList<string> resolvedChannels,
        NotificationEnvelope envelope)
    {
        for (int index = 0; index < resolvedChannels.Count; index++)
        {
            string channelName = resolvedChannels[index];
            if (!_channels.ContainsKey(channelName))
            {
                throw new ArgumentException(
                    $"Unknown notification channel '{channelName}'. Registered channels: {string.Join(", ", _channels.Keys.Order(StringComparer.Ordinal))}.",
                    nameof(envelope));
            }

            if (string.Equals(channelName, KernNotificationDefaults.MailChannel, StringComparison.Ordinal) &&
                string.IsNullOrWhiteSpace(envelope.Recipient.Email))
            {
                throw new ArgumentException(
                    "Notification recipient must include an email address when dispatching to the 'mail' channel.",
                    nameof(envelope));
            }
        }
    }

    private static Dictionary<string, INotificationChannel> BuildChannelMap(IEnumerable<INotificationChannel> channels)
    {
        Dictionary<string, INotificationChannel> map = new(StringComparer.Ordinal);
        foreach (INotificationChannel channel in channels)
        {
            string normalized = KernNotificationValidation.NormalizeChannelName(channel.Name);
            if (!map.TryAdd(normalized, channel))
            {
                throw new InvalidOperationException($"Duplicate notification channel '{normalized}' registered.");
            }
        }

        return map;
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
        Message = "Notification channel {Channel} delivered for recipient hash {RecipientHash}.")]
    private static partial void LogChannelDelivered(ILogger logger, string channel, string recipientHash);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Notification channel {Channel} skipped due to opt-out for recipient hash {RecipientHash}.")]
    private static partial void LogChannelSkipped(ILogger logger, string channel, string recipientHash);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Notification channel {Channel} failed for recipient hash {RecipientHash}.")]
    private static partial void LogChannelFailed(ILogger logger, string channel, string recipientHash);
}
