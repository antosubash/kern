# Multi-Channel Notifications

Kern includes a multi-node notification subsystem spanning `Kern.Core.Notifications`, `Kern.Data.Notifications`, `Kern.Jobs.Notifications`, `Kern.Mail.Notifications`, and `Kern.Realtime.Notifications`. Notifications compose existing Kern packages directly with zero new NuGet or npm packages and zero new packable projects.

## Wiring

Install `KernNotificationsPackage` in `Bootstrap/AppOptions.cs` alongside `KernJobsPackage`, `KernOutboxPackage`, `KernMailPackage`, and `KernRealtimePackage`:

```csharp
options.Packages.Add(new KernNotificationsPackage(notifications =>
{
    if (usePostgres)
    {
        notifications.PostgresConnectionString = databaseUrl;
    }

    notifications.DefaultChannels =
    [
        KernNotificationDefaults.DatabaseChannel,
        KernNotificationDefaults.MailChannel,
        KernNotificationDefaults.RealtimeChannel,
    ];
}));
```

When `PostgresConnectionString` is omitted, `InMemoryNotificationStore` is registered for unit tests and zero-config local development.

## Defining and sending a notification

Implement `INotification` and dispatch via `IKernNotifier` (or stage transactionally through `IKernOutbox.NotifyAsync`):

```csharp
public sealed class TaskAssignedNotification : INotification
{
    public TaskAssignedNotification(int taskId, string title, string assignedBy)
    {
        Type = "task.assigned";
        Title = $"Task assigned: {title}";
        Body = $"{assignedBy} assigned task #{taskId} ('{title}') to you.";
        Href = "/tasks";
        Channels = ["database", "mail", "realtime"];
        Data = new Dictionary<string, string> { ["taskId"] = taskId.ToString(CultureInfo.InvariantCulture) };
    }

    public string Type { get; }
    public string Title { get; }
    public string Body { get; }
    public string? Href { get; }
    public IReadOnlyList<string>? Channels { get; }
    public IReadOnlyDictionary<string, string>? Data { get; }
}
```

### Delivery modes

- **`IKernNotifier.SendAsync(...)`:** Checks per-user opt-out preferences, rejects unknown channel names loudly (Rule 11), and enqueues one durable `SendNotificationJob` per enabled channel when `Kern.Jobs` is installed so transient SMTP or backplane failures retry independently.
- **`IKernNotifier.SendNowAsync(...)`:** Delivers directly in the current scope.
- **`IKernOutbox.NotifyAsync(...)`:** Enlists the notification inside an active PostgreSQL transaction (`kern_outbox_messages`). If the transaction rolls back, zero database notifications, emails, or realtime events are delivered.

## Built-in channels

| Channel | Package | Backing primitive |
| --- | --- | --- |
| `database` | `Kern.Core` / `Kern.Data` | `INotificationStore` (`kern_notifications`, idempotent `ON CONFLICT (id) DO NOTHING`) |
| `mail` | `Kern.Mail` | `IKernMailer` + pure C# Blazor SSR `NotificationEmailTemplate` |
| `realtime` | `Kern.Realtime` | Private `users:{userId}` channel via `IKernBroadcaster` |

Custom channels implement `INotificationChannel` and register via DI (`TryAddEnumerable`).

## Preferences and pagination

Per-user opt-out preferences live in `kern_notification_preferences` (all channels default to enabled). `SendNotificationJobHandler` re-checks opt-out preferences immediately before executing a queued delivery.

`INotificationStore` provides ownership-scoped `GetByIdAsync`, `MarkAsReadAsync`, `MarkAllAsReadAsync`, `GetUnreadCountAsync`, `ListRecentAsync`, `GetPageAsync` (`Paginated<NotificationRecord>`), and `GetCursorPageAsync` (`CursorPage<NotificationRecord>` backed by tamper-evident `IKernCursorCodec`).

## Security and privacy

- **Rule 14 redaction:** Telemetry (`KernDiagnostics.NotificationsSource` / `KernDiagnostics.NotificationsMeter`) and logs emit only bounded `kern.notification.channel`, `kern.notification.mode`, `kern.notification.outcome` tags and SHA-256 `kern.notification.recipient_hash`. Titles, bodies, subjects, emails, and raw recipient IDs are never logged or traced.
- **Rule 15 revocation:** Realtime notifications push exclusively to private `users:{userId}` channels. Revoked sessions are aborted across nodes by `KernRealtimeBridgeService` and immediately stop receiving deliveries.
- **URL safety:** `Href` allows only safe app-relative paths (`/tasks`) or absolute `http`/`https` URLs; `javascript:`, `//`, and `/\` values are rejected.

## Blazor SSR bell component

Render the zero-JavaScript `KernNotificationBell` component (`Kern.Core.Notifications`) with Rule 16 `/vendor/kern-ui/kern-ui.css` tokens:

```razor
<KernNotificationBell UnreadCount="@UnreadCount" Href="/notifications" />
```

## Playground example

`samples/Kern.Playground` wires `KernNotificationsPackage` in `Bootstrap/AppOptions.cs`, exposes `Routes/NotificationRoutes.cs` (`/api/notifications`, `/api/notifications/unread-count`, `/api/notifications/{id}/read`, `/api/notifications/read-all`, `/api/notifications/preferences`, and `POST /api/tasks/{id}/assign`), and renders notification bells in both Blazor SSR (`/ssr`, `/notifications`) and Inertia (`/tasks`).
