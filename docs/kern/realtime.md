# Multi-Node Realtime & Broadcasting

`Kern.Realtime` provides multi-node real-time broadcasting built on native ASP.NET Core SignalR with a pluggable backplane (`IRealtimeBackplane`). Web handlers and headless `queue:work` workers publish messages through `IKernBroadcaster`, while connected SignalR clients receive events across every node in the cluster without sticky sessions or node-local durable state.

## Architecture

`Kern.Realtime` wraps ASP.NET Core SignalR directly and adds only channel authorization, startup validation, broadcasting, and backplane fan-out:

- **Native SignalR hub:** Clients connect over SignalR (WebSockets, Server-Sent Events, or long polling) at `KernRealtimeOptions.HubPath` (default `"/_kern/realtime"`).
- **Pluggable backplane (`IRealtimeBackplane`):** Every published `RealtimeMessage` is sent to the configured backplane so web nodes and headless workers share one delivery fabric.
  - `PostgresRealtimeBackplane` uses PostgreSQL `LISTEN`/`NOTIFY` for zero-infrastructure multi-node fan-out.
  - `InMemoryRealtimeBackplane` provides a single-process fake for tests and zero-config local development.
  - External brokers (for example, Redis or NATS) can plug in by registering a custom `IRealtimeBackplane`.
- **Fail-closed channels:** Clients can subscribe only to channels explicitly registered with `AddPublicChannel` or `AddChannel`. Unknown channels are rejected.

## Wiring in `Bootstrap/AppOptions.cs`

Configure services with `AddKernRealtime` and map the hub endpoint with `MapKernRealtime` inside `Bootstrap/AppOptions.cs`:

```csharp
using Kern.Core;
using Kern.Realtime;

string? databaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");

KernOptions options = new()
{
    ConfigureServices = services =>
    {
        services.AddKernRealtime(realtime =>
        {
            realtime.PostgresConnectionString = databaseUrl;
            realtime.PostgresChannel = "kern_realtime";

            realtime.AddPublicChannel("announcements");
            realtime.AddPublicChannel("status:{service}");

            realtime.AddChannel("users:{userId}", (context, ct) =>
            {
                string? currentUserId = context.User.FindFirst("sub")?.Value;
                bool allowed = string.Equals(
                    currentUserId,
                    context.Parameters["userId"],
                    StringComparison.Ordinal);

                return ValueTask.FromResult(allowed);
            });
        });
    },
    ConfigureEndpoints = app =>
    {
        app.MapKernRealtime();
    },
};
```

When `PostgresConnectionString` is set, `AddKernRealtime` registers `PostgresRealtimeBackplane`; when it is `null`, it registers `InMemoryRealtimeBackplane`.

## Configuration (`KernRealtimeOptions`)

| Property | Type | Default | Description |
| --- | --- | --- | --- |
| `HubPath` | `string` | `"/_kern/realtime"` | Route path where `MapKernRealtime()` maps the SignalR hub. |
| `PostgresConnectionString` | `string?` | `null` | When set, uses `PostgresRealtimeBackplane`; when `null`, uses `InMemoryRealtimeBackplane`. |
| `PostgresChannel` | `string` | `"kern_realtime"` | PostgreSQL `LISTEN`/`NOTIFY` channel name (`^[a-z][a-z0-9_]{0,62}$`). |
| `MaxPayloadBytes` | `int` | `7000` | Maximum UTF-8 byte length of the serialized `RealtimeMessage` envelope (valid range `256..7500`, safely below PostgreSQL's 8,000-byte `NOTIFY` cap). |
| `ReconnectMin` | `TimeSpan` | `50ms` (`TimeSpan.FromMilliseconds(50)`) | Initial delay before retrying a dropped `LISTEN` connection. Must be `> TimeSpan.Zero`. |
| `ReconnectMax` | `TimeSpan` | `2s` (`TimeSpan.FromSeconds(2)`) | Upper bound for exponential `LISTEN` reconnect backoff. Must be `>= ReconnectMin`. |
| `Channels` | `IList<KernChannelRegistration>` | `[]` | Registered public and authorized channels (populated by `AddPublicChannel` / `AddChannel`). |

## Channel Registration & Authorization

Channels are **fail-closed**: any subscription request that does not match a registered pattern or fails authorization is denied.

- `AddPublicChannel(string pattern)` registers an anonymous channel (`AllowAnonymous = true`).
- `AddChannel(string pattern, Func<KernChannelContext, CancellationToken, ValueTask<bool>>? authorizeAsync = null)` registers an authenticated channel (`AllowAnonymous = false`). When `authorizeAsync` is provided, it must return `true` for the connection to join the channel.

Authorization delegates receive a `KernChannelContext`:

| Property | Type | Description |
| --- | --- | --- |
| `Channel` | `string` | Concrete channel name requested by the client. |
| `User` | `ClaimsPrincipal` | Authenticated caller principal from the SignalR hub context. |
| `ConnectionId` | `string` | Active SignalR connection identifier. |
| `Parameters` | `IReadOnlyDictionary<string, string>` | Route parameters extracted from the channel pattern (for example, `userId` from `users:{userId}`). |
| `Services` | `IServiceProvider` | Scoped service provider for database or policy lookups during authorization. |

## Broadcasting from Handlers and Workers

Inject `IKernBroadcaster` in HTTP handlers, services, or `IKernJobHandler<TJob>` implementations running inside headless `queue:work` processes:

```csharp
public interface IKernBroadcaster
{
    Task BroadcastAsync(
        string channel,
        string eventName,
        object? payload = null,
        CancellationToken cancellationToken = default);

    Task InvalidateAsync(
        string channel,
        CancellationToken cancellationToken = default);
}
```

Example inside an HTTP handler or background job:

```csharp
public sealed class InvoicePaidHandler(IKernBroadcaster broadcaster)
    : IKernJobHandler<InvoicePaid>
{
    public async Task HandleAsync(InvoicePaid job, CancellationToken cancellationToken)
    {
        // Preferred: signal clients to refetch authoritative state over HTTP.
        await broadcaster.InvalidateAsync($"invoices:{job.InvoiceId}", cancellationToken);

        // Or push a small, non-sensitive event payload directly.
        await broadcaster.BroadcastAsync(
            $"orgs:{job.OrgId}",
            "invoice.paid",
            new { job.InvoiceId },
            cancellationToken);
    }
}
```

Because `IKernBroadcaster` publishes through `IRealtimeBackplane`, a worker node with no open client sockets delivers events seamlessly to clients connected to any web node.

## PostgreSQL `LISTEN`/`NOTIFY` Backplane

`PostgresRealtimeBackplane` (`Kern.Realtime.Drivers`) implements `IRealtimeBackplane` and `IAsyncDisposable` with production-safe connection management:

- **Pooled publish path:** `PublishAsync` validates `message.Channel` (`^[a-z][a-z0-9:._-]{0,127}$`, no empty segments) and `message.Event` (`^[a-z][a-z0-9:._-]{0,63}$`), serializes `RealtimeMessage` as camelCase JSON, enforces `MaxPayloadBytes` in UTF-8 bytes, and calls parameterized `SELECT pg_notify(@channel, @payload);` over an `NpgsqlDataSource`.
- **Dedicated non-pooled `LISTEN` connection:** The listener builds its connection string with `Pooling = false` so the session-scoped `LISTEN` connection is never returned to the shared pool.
- **Race-free subscription startup:** `SubscribeAsync` awaits readiness until `LISTEN <postgresChannel>;` has executed on PostgreSQL before returning the subscription disposable, so immediate `PublishAsync` calls observe the notification reliably.
- **Isolated subscriber dispatch:** `Notification` callbacks deserialize JSON inside a `try/catch (JsonException)` and push envelopes onto each subscriber's unbounded `Channel<RealtimeMessage>` (`SingleReader = true`, `AllowSynchronousContinuations = false`). User handlers never run on Npgsql's read thread, and exceptions inside one subscriber are isolated and logged without stopping other subscribers.
- **Automatic reconnect with backoff & jitter:** Transient `NpgsqlException`, `IOException`, `EndOfStreamException`, and `TimeoutException` disconnects log only the exception type name and retry after `ReconnectMin` doubling up to `ReconnectMax`, with up to 25% (capped at 100 ms) cryptographic jitter (`RandomNumberGenerator.GetInt32`).

### Pluggable Custom Backplanes

To swap in Redis, NATS, or another pub/sub broker, implement `IRealtimeBackplane` and register it in DI before or instead of the default driver:

```csharp
public interface IRealtimeBackplane
{
    Task PublishAsync(RealtimeMessage message, CancellationToken cancellationToken = default);

    Task<IAsyncDisposable> SubscribeAsync(
        Func<RealtimeMessage, CancellationToken, ValueTask> handler,
        CancellationToken cancellationToken = default);
}
```

## Security & Payload Hygiene

- **Invalidation-first:** Prefer `InvalidateAsync(channel)` over pushing large or sensitive domain objects through pub/sub. Clients react to the invalidation signal by refetching authorized state over normal HTTP/Inertia endpoints, keeping payloads tiny and authorization centralized.
- **No raw payloads in logs or errors:** Malformed `NOTIFY` envelopes, connection failures, and subscriber exceptions never log message payloads, raw JSON parser messages, or connection strings. Warning logs record only channel identifiers, exception type names, and retry delays.
- **Envelope size cap:** Keeping `MaxPayloadBytes` at its `7000`-byte default ensures serialized envelopes fit comfortably below PostgreSQL's 8,000-byte `NOTIFY` limit while bounding broadcast memory per event.

## Testing

Per `RULES.md`:

- **Shared backplane contract (Rule 19):** Run the same publish/subscribe, ordering, unsubscribe, and bad-input test suite against both `InMemoryRealtimeBackplane` and `PostgresRealtimeBackplane`.
- **In-memory fast path:** Use `InMemoryRealtimeBackplane` when testing authorization rules, broadcasting handlers, or jobs without PostgreSQL.
- **End-to-end SignalR tests:** Connect with `Microsoft.AspNetCore.SignalR.Client` against a `WebApplicationFactory` host (or multiple host instances sharing a `KernPostgresTestDatabase` for cross-node fan-out) to verify public channels, fail-closed authorization, `BroadcastAsync`, and `InvalidateAsync`.
- **Bad input coverage (Rule 20):** Test unknown channels, unauthorized users, invalid channel/event names, empty segments, malformed `NOTIFY` JSON, and envelopes exceeding `MaxPayloadBytes`.
