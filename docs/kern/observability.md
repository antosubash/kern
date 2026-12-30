# Observability & OpenTelemetry

Kern splits observability into two layers so applications pay zero dependency cost unless they opt into an exporter SDK:

- **`KernDiagnostics` (`Kern.Core.Diagnostics`)** — zero-dependency `ActivitySource` and `Meter` descriptors using only `System.Diagnostics` and `System.Diagnostics.Metrics`. Every Kern subsystem emits OpenTelemetry-compatible traces and metrics through these descriptors with strict Rule 14 redaction.
- **`Kern.Observability`** — opt-in `IKernPackage` (`KernObservabilityPackage`) built on official OpenTelemetry SDK packages (`OpenTelemetry.Extensions.Hosting`, ASP.NET Core, HttpClient, Runtime, `Npgsql.OpenTelemetry`, and OTLP export), startup validation (`KernObservabilityValidator`), and the `telemetry:info` CLI command.

## `KernDiagnostics` Sources & Meters

Every source and meter shares version `1.0.0` (`KernDiagnostics.Version`) and is listed in `KernDiagnostics.AllSourceNames` and `KernDiagnostics.AllMeterNames`.

| Constant | Name | `ActivitySource` | `Meter` |
| --- | --- | --- | --- |
| `JobsName` | `Kern.Jobs` | `JobsSource` | `JobsMeter` |
| `WorkflowsName` | `Kern.Workflows` | `WorkflowsSource` | `WorkflowsMeter` |
| `RealtimeName` | `Kern.Realtime` | `RealtimeSource` | `RealtimeMeter` |
| `AIName` | `Kern.AI` | `AISource` | `AIMeter` |
| `AuthName` | `Kern.Auth` | `AuthSource` | `AuthMeter` |
| `CacheName` | `Kern.Cache` | `CacheSource` | `CacheMeter` |
| `RateLimitingName` | `Kern.RateLimiting` | `RateLimitingSource` | `RateLimitingMeter` |

### Metrics Emitted

| Instrument | Metric Name | Unit | Meter | Description |
| --- | --- | --- | --- | --- |
| `JobsExecuted` | `kern.jobs.executed` | `{job}` | `Kern.Jobs` | Background jobs executed by Kern queue workers. |
| `JobDurationMs` | `kern.job.duration` | `ms` | `Kern.Jobs` | Background job execution duration in milliseconds. |
| `WorkflowsAdvanced` | `kern.workflows.advanced` | `{run}` | `Kern.Workflows` | Workflow advance attempts processed by Kern workers. |
| `WorkflowDurationMs` | `kern.workflow.duration` | `ms` | `Kern.Workflows` | Workflow advance execution duration in milliseconds. |
| `RealtimeBroadcasts` | `kern.realtime.broadcasts` | `{message}` | `Kern.Realtime` | Realtime messages published through the Kern broadcaster. |
| `AITurns` | `kern.ai.turns` | `{turn}` | `Kern.AI` | Durable AI agent turns executed. |
| `AITurnDurationMs` | `kern.ai.turn.duration` | `ms` | `Kern.AI` | Durable AI agent turn duration in milliseconds. |
| `AuthEvents` | `kern.auth.events` | `{event}` | `Kern.Auth` | Authentication session lifecycle actions. |
| `CacheOperations` | `kern.cache.operations` | `{operation}` | `Kern.Cache` | Distributed cache store operations. |
| `RateLimitDecisions` | `kern.ratelimit.decisions` | `{decision}` | `Kern.RateLimiting` | Distributed rate limit permit decisions. |

### Key Spans & Tags

| Subsystem | Activity Name | Tags |
| --- | --- | --- |
| `Kern.Jobs` | `kern.job.execute` | `kern.job.type`, `kern.job.queue`, `kern.job.attempt`, `kern.job.outcome` (`succeeded`, `retried`, `failed`, `cancelled`, `lease_lost`, `unregistered`) |
| `Kern.Workflows` | `kern.workflow.advance` | `kern.workflow.name`, `kern.workflow.queue`, `kern.workflow.outcome` (`completed`, `suspended`, `retried`, `failed`, `cancelled`, `lease_lost`, `unregistered`) |
| `Kern.Realtime` | `kern.realtime.broadcast` | `kern.realtime.channel_prefix`, `kern.realtime.event` |
| `Kern.AI` | `kern.ai.turn` | `kern.ai.agent`, `kern.ai.round`, `kern.ai.pending_approvals`, `kern.ai.outcome` (`completed`, `awaiting_approval`, `conflict`, `failed`) — never prompt or response text |
| `Kern.Auth` | `kern.auth.sign_in`, `kern.auth.sign_out`, `kern.auth.revoke_session`, `kern.auth.revoke_user` | `kern.auth.action` only |

## Wiring in `Bootstrap/AppOptions.cs`

Register `KernObservabilityPackage` via `options.Packages` (or use `AddKernObservability` directly). All configuration problems are collected and reported together before the first request (Rule 10).

```csharp
using Kern.Core;
using Kern.Observability;

KernOptions options = new()
{
    AppName = "MyApp",
    Packages =
    {
        new KernObservabilityPackage(otel =>
        {
            otel.ServiceName = "my-app";
            // Optional: falls back to OTEL_EXPORTER_OTLP_ENDPOINT when unset.
            otel.OtlpEndpoint = new Uri("https://otel.internal:4317");
            otel.ExcludePath("/up");
            otel.ExcludePath("/healthz");

            // Escape hatches for full OpenTelemetry SDK customization:
            otel.ConfigureTracing = tracing => { /* custom processors, samplers, exporters */ };
            otel.ConfigureMetrics = metrics => { /* custom views, readers, exporters */ };
            otel.ConfigureLogging = logging => { /* custom log processors or exporters */ };
        }),
    },
};
```

### Configuration & Environment Variables

| Option / Env Var | Description |
| --- | --- |
| `ServiceName` | OpenTelemetry `service.name` resource attribute (default `"kern-app"`). Must match `^[A-Za-z0-9][A-Za-z0-9._-]*$` (max 128 chars). |
| `ServiceVersion` | Optional OpenTelemetry `service.version` resource attribute (non-blank when set, max 64 chars). |
| `OtlpEndpoint` | Explicit OTLP collector URI (`http://` or `https://`). Must not contain userinfo (`user:pass@`) or secrets. |
| `OtlpProtocol` | OTLP export protocol (`OtlpExportProtocol.Grpc` by default). |
| `UseEnvironmentOtlpEndpoint` | Enables falling back to `OTEL_EXPORTER_OTLP_ENDPOINT` when `OtlpEndpoint` is unset (default `true`). |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | Standard OpenTelemetry environment variable used when `OtlpEndpoint` is not explicitly configured. |
| `AddSource(string name)` / `AddMeter(string name)` | Registers additional custom `ActivitySource` or `Meter` names (must match `^[A-Za-z][A-Za-z0-9._-]*$`). |
| `ExcludePath(string path)` / `ClearExcludedPaths()` | Excludes noisy HTTP paths from ASP.NET Core request tracing (defaults to `["/up"]`). Paths must start with `/` and must not contain `?` or `#`. |
| `ConfigureTracing` | Direct escape hatch receiving the OpenTelemetry `TracerProviderBuilder` (for custom `BaseProcessor<Activity>`, samplers, or exporters). |
| `ConfigureMetrics` | Direct escape hatch receiving the OpenTelemetry `MeterProviderBuilder`. |
| `ConfigureLogging` | Direct escape hatch receiving `OpenTelemetryLoggerOptions`. |

## Privacy & Redaction Guarantees (Rule 14)

Telemetry leaves the application boundary into collectors, dashboards, and log stores. Kern enforces strict redaction across every span, metric, validation error, and CLI report:

- **No prompts or model outputs:** `Kern.AI` never attaches user prompts, tool arguments, tool outputs, session state JSON, or assistant responses to spans or metrics.
- **No job or workflow payloads:** `Kern.Jobs` and `Kern.Workflows` emit only registered type names, queue names, attempt counts, and outcomes — never serialized payloads or `JsonException` fragments.
- **No dynamic channel IDs or broadcast payloads:** `Kern.Realtime` strips everything from the first `:` onward via `KernDiagnostics.GetChannelPrefix` (for example, `users:42` → `users`, `workflows:abc` → `workflows`, `tasks` → `tasks`) and never records payloads.
- **No auth identifiers or secrets:** `Kern.Auth` tags only `kern.auth.action` — never user IDs, emails, session IDs, cookie keys, or tokens.
- **No raw exception messages:** Failed spans record `ActivityStatusCode.Error` without copying potentially sensitive exception messages into tags. ASP.NET Core and `HttpClient` instrumentations explicitly configure `RecordException = false`, and OpenTelemetry logging sets `IncludeScopes = false` and `ParseStateValues = false`.
- **No URI userinfo, paths, or query strings:** `KernObservabilityValidator` rejects OTLP URIs containing `userinfo` without echoing credentials in startup errors, and `telemetry:info` formats the endpoint using only scheme, host, and non-default port (omitting userinfo, path, query, and fragment).

## CLI Command: `telemetry:info`

Inspect the resolved observability configuration (service name, redacted OTLP endpoint, registered `ActivitySource` / `Meter` names, and excluded paths) without starting the web server:

```bash
dotnet run --project samples/Kern.Playground -- telemetry:info
```

Query parameters and credentials are redacted before printing so API keys passed on a collector URL never appear in terminal output or CI logs.

## Multi-Node Safe by Default

- **Stateless exporters:** No node-local trace stores or durable telemetry queues; each web and worker node exports independently via standard OTLP.
- **W3C trace context propagation:** Built directly on .NET `Activity` / `ActivitySource` and OpenTelemetry ASP.NET Core / `HttpClient` / Npgsql instrumentation, propagating standard `traceparent` / `tracestate` headers across HTTP calls and database operations without sticky sessions.

## Testing

Because `KernDiagnostics` uses standard .NET diagnostics primitives, tests can inspect telemetry with zero collector infrastructure:

- **Unit tests:** Attach `ActivityListener` (matching `source.Name`) and `MeterListener` (matching `instrument.Meter.Name`) to capture spans and measurements directly. Filter by unique job, workflow, event, or agent names so parallel tests never interfere.
- **Integration tests:** Register `KernObservabilityPackage` with `ConfigureTracing = t => t.AddProcessor(new SimpleActivityExportProcessor(exporter))` using a custom in-memory `BaseExporter<Activity>` or `BaseProcessor<Activity>` to verify end-to-end ASP.NET Core instrumentation, health-path filtering, and span export.
- **Redaction assertions:** Always seed tests with distinctive secret sentinel strings in prompts, payloads, user IDs, emails, session IDs, and endpoint query parameters, then assert that no span tag, metric tag, startup error, or CLI output contains them.
