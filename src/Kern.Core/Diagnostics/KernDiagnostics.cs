using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Kern.Core.Diagnostics;

/// <summary>
/// Shared, zero-dependency OpenTelemetry-compatible <see cref="ActivitySource"/> and <see cref="Meter"/>
/// descriptors used across Kern subsystems. Contains no mutable application state; listeners attach
/// externally via <see cref="ActivityListener"/>, <see cref="MeterListener"/>, or OpenTelemetry SDKs.
/// </summary>
public static class KernDiagnostics
{
    public const string JobsName = "Kern.Jobs";
    public const string WorkflowsName = "Kern.Workflows";
    public const string RealtimeName = "Kern.Realtime";
    public const string AIName = "Kern.AI";
    public const string AuthName = "Kern.Auth";
    public const string CacheName = "Kern.Cache";
    public const string RateLimitingName = "Kern.RateLimiting";
    public const string MailName = "Kern.Mail";
    public const string StorageName = "Kern.Storage";
    public const string LocksName = "Kern.Locks";
    public const string OutboxName = "Kern.Outbox";
    public const string IdempotencyName = "Kern.Idempotency";
    public const string NotificationsName = "Kern.Notifications";
    public const string WebhooksName = "Kern.Webhooks";
    public const string FeaturesName = "Kern.Features";
    public const string PermissionsName = "Kern.Permissions";
    public const string SettingsName = "Kern.Settings";
    public const string AuditName = "Kern.Audit";
    public const string EventsName = "Kern.Events";

    public const string Version = "1.0.0";

    public static IReadOnlyList<string> AllSourceNames { get; } =
    [
        JobsName,
        WorkflowsName,
        RealtimeName,
        AIName,
        AuthName,
        CacheName,
        RateLimitingName,
        MailName,
        StorageName,
        LocksName,
        OutboxName,
        IdempotencyName,
        NotificationsName,
        WebhooksName,
        FeaturesName,
        PermissionsName,
        SettingsName,
        AuditName,
        EventsName,
    ];

    public static IReadOnlyList<string> AllMeterNames { get; } =
    [
        JobsName,
        WorkflowsName,
        RealtimeName,
        AIName,
        AuthName,
        CacheName,
        RateLimitingName,
        MailName,
        StorageName,
        LocksName,
        OutboxName,
        IdempotencyName,
        NotificationsName,
        WebhooksName,
        FeaturesName,
        PermissionsName,
        SettingsName,
        AuditName,
        EventsName,
    ];

    public static ActivitySource JobsSource { get; } = new(JobsName, Version);

    public static ActivitySource WorkflowsSource { get; } = new(WorkflowsName, Version);

    public static ActivitySource RealtimeSource { get; } = new(RealtimeName, Version);

    public static ActivitySource AISource { get; } = new(AIName, Version);

    public static ActivitySource AuthSource { get; } = new(AuthName, Version);

    public static ActivitySource CacheSource { get; } = new(CacheName, Version);

    public static ActivitySource RateLimitingSource { get; } = new(RateLimitingName, Version);

    public static ActivitySource MailSource { get; } = new(MailName, Version);

    public static ActivitySource StorageSource { get; } = new(StorageName, Version);

    public static ActivitySource LocksSource { get; } = new(LocksName, Version);

    public static ActivitySource OutboxSource { get; } = new(OutboxName, Version);

    public static ActivitySource IdempotencySource { get; } = new(IdempotencyName, Version);

    public static ActivitySource NotificationsSource { get; } = new(NotificationsName, Version);

    public static ActivitySource WebhooksSource { get; } = new(WebhooksName, Version);

    public static ActivitySource FeaturesSource { get; } = new(FeaturesName, Version);

    public static ActivitySource PermissionsSource { get; } = new(PermissionsName, Version);

    public static ActivitySource SettingsSource { get; } = new(SettingsName, Version);

    public static ActivitySource AuditSource { get; } = new(AuditName, Version);

    public static ActivitySource EventsSource { get; } = new(EventsName, Version);

    public static Meter JobsMeter { get; } = new(JobsName, Version);

    public static Meter WorkflowsMeter { get; } = new(WorkflowsName, Version);

    public static Meter RealtimeMeter { get; } = new(RealtimeName, Version);

    public static Meter AIMeter { get; } = new(AIName, Version);

    public static Meter AuthMeter { get; } = new(AuthName, Version);

    public static Meter CacheMeter { get; } = new(CacheName, Version);

    public static Meter RateLimitingMeter { get; } = new(RateLimitingName, Version);

    public static Meter MailMeter { get; } = new(MailName, Version);

    public static Meter StorageMeter { get; } = new(StorageName, Version);

    public static Meter LocksMeter { get; } = new(LocksName, Version);

    public static Meter OutboxMeter { get; } = new(OutboxName, Version);

    public static Meter IdempotencyMeter { get; } = new(IdempotencyName, Version);

    public static Meter NotificationsMeter { get; } = new(NotificationsName, Version);

    public static Meter WebhooksMeter { get; } = new(WebhooksName, Version);

    public static Meter FeaturesMeter { get; } = new(FeaturesName, Version);

    public static Meter PermissionsMeter { get; } = new(PermissionsName, Version);

    public static Meter SettingsMeter { get; } = new(SettingsName, Version);

    public static Meter AuditMeter { get; } = new(AuditName, Version);

    public static Meter EventsMeter { get; } = new(EventsName, Version);

    public static Counter<long> JobsExecuted { get; } = JobsMeter.CreateCounter<long>(
        "kern.jobs.executed",
        unit: "{job}",
        description: "Number of background jobs executed by Kern queue workers.");

    public static Histogram<double> JobDurationMs { get; } = JobsMeter.CreateHistogram<double>(
        "kern.job.duration",
        unit: "ms",
        description: "Duration of background job execution in milliseconds.");

    public static Counter<long> SchedulesTriggered { get; } = JobsMeter.CreateCounter<long>(
        "kern.schedules.triggered",
        unit: "{trigger}",
        description: "Number of recurring schedule dispatch triggers processed by Kern.");

    public static Counter<long> JobsDeduplicated { get; } = JobsMeter.CreateCounter<long>(
        "kern.jobs.deduplicated",
        unit: "{job}",
        description: "Number of unique job dispatches rejected or merged because an identical job is active.");

    public static Counter<long> JobBatchTransitions { get; } = JobsMeter.CreateCounter<long>(
        "kern.job_batches.transitions",
        unit: "{transition}",
        description: "Number of durable job batch and chain lifecycle transitions.");

    public static Counter<long> WorkflowsAdvanced { get; } = WorkflowsMeter.CreateCounter<long>(
        "kern.workflows.advanced",
        unit: "{run}",
        description: "Number of workflow advance attempts processed by Kern workers.");

    public static Histogram<double> WorkflowDurationMs { get; } = WorkflowsMeter.CreateHistogram<double>(
        "kern.workflow.duration",
        unit: "ms",
        description: "Duration of a workflow advance execution in milliseconds.");

    public static Counter<long> RealtimeBroadcasts { get; } = RealtimeMeter.CreateCounter<long>(
        "kern.realtime.broadcasts",
        unit: "{message}",
        description: "Number of realtime messages published through the Kern broadcaster.");

    public static Counter<long> AITurns { get; } = AIMeter.CreateCounter<long>(
        "kern.ai.turns",
        unit: "{turn}",
        description: "Number of durable AI agent turns executed.");

    public static Histogram<double> AITurnDurationMs { get; } = AIMeter.CreateHistogram<double>(
        "kern.ai.turn.duration",
        unit: "ms",
        description: "Duration of a durable AI agent turn in milliseconds.");

    public static Counter<long> AuthEvents { get; } = AuthMeter.CreateCounter<long>(
        "kern.auth.events",
        unit: "{event}",
        description: "Number of authentication session lifecycle actions.");

    public static Counter<long> CacheOperations { get; } = CacheMeter.CreateCounter<long>(
        "kern.cache.operations",
        unit: "{operation}",
        description: "Number of distributed cache store operations.");

    public static Counter<long> RateLimitDecisions { get; } = RateLimitingMeter.CreateCounter<long>(
        "kern.ratelimit.decisions",
        unit: "{decision}",
        description: "Number of distributed rate limit permit decisions.");

    public static Counter<long> MailSent { get; } = MailMeter.CreateCounter<long>(
        "kern.mail.sent",
        unit: "{message}",
        description: "Number of transactional email delivery attempts.");

    public static Histogram<double> MailDurationMs { get; } = MailMeter.CreateHistogram<double>(
        "kern.mail.duration",
        unit: "ms",
        description: "Duration of transactional email transport delivery in milliseconds.");

    public static Counter<long> StorageOperations { get; } = StorageMeter.CreateCounter<long>(
        "kern.storage.operations",
        unit: "{operation}",
        description: "Number of object storage operations.");

    public static Counter<long> StorageBytes { get; } = StorageMeter.CreateCounter<long>(
        "kern.storage.bytes",
        unit: "By",
        description: "Number of bytes written to or read from object storage.");

    public static Counter<long> LockOperations { get; } = LocksMeter.CreateCounter<long>(
        "kern.lock.operations",
        unit: "{operation}",
        description: "Number of distributed lock operations.");

    public static Counter<long> OutboxMessagesRelayed { get; } = OutboxMeter.CreateCounter<long>(
        "kern.outbox.messages.relayed",
        unit: "{message}",
        description: "Number of transactional outbox messages relayed to subsystem handlers.");

    public static Counter<long> IdempotencyRequests { get; } = IdempotencyMeter.CreateCounter<long>(
        "kern.idempotency.requests",
        unit: "{request}",
        description: "Number of HTTP requests processed by the Kern idempotency filter.");

    public static Counter<long> NotificationsSent { get; } = NotificationsMeter.CreateCounter<long>(
        "kern.notifications.sent",
        unit: "{notification}",
        description: "Number of multi-channel notification delivery outcomes.");

    public static Histogram<double> NotificationDurationMs { get; } = NotificationsMeter.CreateHistogram<double>(
        "kern.notifications.duration",
        unit: "ms",
        description: "Duration of notification channel delivery in milliseconds.");

    public static Counter<long> WebhooksVerified { get; } = WebhooksMeter.CreateCounter<long>(
        "kern.webhooks.verified",
        unit: "{request}",
        description: "Number of incoming webhook signature verification attempts.");

    public static Counter<long> WebhooksDelivered { get; } = WebhooksMeter.CreateCounter<long>(
        "kern.webhooks.delivered",
        unit: "{attempt}",
        description: "Number of outgoing webhook HTTP delivery attempts.");

    public static Histogram<double> WebhookDeliveryDurationMs { get; } = WebhooksMeter.CreateHistogram<double>(
        "kern.webhook.delivery.duration",
        unit: "ms",
        description: "Duration of outgoing webhook HTTP delivery attempts in milliseconds.");

    public static Counter<long> FeatureEvaluations { get; } = FeaturesMeter.CreateCounter<long>(
        "kern.features.evaluations",
        unit: "{evaluation}",
        description: "Number of feature flag evaluations performed by Kern.");

    public static Counter<long> PermissionEvaluations { get; } = PermissionsMeter.CreateCounter<long>(
        "kern.permissions.evaluations",
        unit: "{evaluation}",
        description: "Number of permission evaluations performed by Kern.");

    public static Counter<long> SettingOperations { get; } = SettingsMeter.CreateCounter<long>(
        "kern.settings.operations",
        unit: "{operation}",
        description: "Number of runtime setting read, write, and reset operations performed by Kern.");

    public static Counter<long> AuditEvents { get; } = AuditMeter.CreateCounter<long>(
        "kern.audit.events",
        unit: "{event}",
        description: "Number of audit trail events recorded by Kern.");

    public static Counter<long> EventsDispatched { get; } = EventsMeter.CreateCounter<long>(
        "kern.events.dispatched",
        unit: "{event}",
        description: "Number of domain event listener executions dispatched by Kern.");

    /// <summary>
    /// Returns the static prefix of a realtime channel name before the first ':' delimiter
    /// so dynamic identifiers (such as user or workflow IDs) never leak into traces or metrics.
    /// </summary>
    public static string GetChannelPrefix(string channel)
    {
        if (string.IsNullOrEmpty(channel))
        {
            return string.Empty;
        }

        int colonIndex = channel.IndexOf(':', StringComparison.Ordinal);
        return colonIndex > 0 ? channel[..colonIndex] : channel;
    }
}
