# HTTP Idempotency (`Idempotency-Key`)

Kern provides multi-node safe `Idempotency-Key` support for unsafe HTTP methods (`POST`, `PUT`, `PATCH`, `DELETE`) so clients can safely retry requests across multiple web nodes without duplicating side effects (Rule 9).

- **Core API, filter, fake & CLI (`Kern.Core.Idempotency`):** `IIdempotencyStore`, `KernIdempotencyOptions`, `KernIdempotencyValidation`, `KernIdempotencyValidator`, `KernIdempotencyEndpointFilter`, `.RequireIdempotency(...)`, `InMemoryIdempotencyStore`, and `idempotency:prune`.
- **PostgreSQL driver & package (`Kern.Data.Idempotency`):** `KernIdempotencyPackage`, `KernIdempotencyDataValidator`, `AddKernIdempotency`, and `PostgresIdempotencyStore` (`kern_idempotency_keys` table, advisory lock `739182655`, authoritative `now()` clock).
- **Redis driver (`Kern.Redis`):** `RedisIdempotencyStore` (atomic Lua scripts over Redis server `TIME`, Cluster-safe `{prefix:idem}` hash tag, SHA-256 scope hashes).

## Package & Wiring in `Bootstrap/AppOptions.cs`

Register `KernIdempotencyPackage` in `Bootstrap/AppOptions.cs`:

```csharp
using Kern.Core;
using Kern.Data.Idempotency;

string? databaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");

KernOptions options = new()
{
    AppName = "MyApp",
    Packages =
    {
        new KernIdempotencyPackage(idempotency =>
        {
            if (!string.IsNullOrWhiteSpace(databaseUrl))
            {
                idempotency.PostgresConnectionString = databaseUrl;
            }
        }),
    },
};
```

When `PostgresConnectionString` is `null`, `KernIdempotencyPackage` registers `InMemoryIdempotencyStore` for tests and zero-config local development. It also automatically registers `KernIdempotencyBufferingMiddleware` so request bodies are buffered and hashed before Minimal API JSON model binding consumes the stream (if you wire `IIdempotencyStore` manually without `KernIdempotencyPackage`, call `app.UseMiddleware<KernIdempotencyBufferingMiddleware>()`). To use Redis instead, add `KernRedisPackage` (registration order does not matter); see [Redis Backplane Drivers](./redis.md).

## Protecting Endpoints

Attach `.RequireIdempotency()` to any unsafe Minimal API endpoint or route group:

```csharp
routes.MapPost("/tasks", CreateTaskHandler)
    .RequireIdempotency(); // optional header by default (RequiredByDefault = false)

routes.MapPost("/payments", CreatePaymentHandler)
    .RequireIdempotency(required: true); // reject missing Idempotency-Key with 400
```

## Protocol Semantics

Requests carrying an `Idempotency-Key` header are scoped by the SHA-256 hash of `(key, partition, method, path)` and fingerprinted by the SHA-256 hash of `(method, path, queryString, normalizedContentType, bodyHash)`.

| Scenario | HTTP Status | Behavior |
| --- | --- | --- |
| Missing header (`required: false`) | Handler status | Passes through directly without touching the store. |
| Missing header (`required: true`) | `400 Bad Request` | Returns `ProblemDetails` (`code: "idempotency_key_missing"`). |
| Blank, whitespace, too long, disallowed charset, or multiple header values | `400 Bad Request` | Returns `ProblemDetails` (`code: "idempotency_key_invalid"`) without echoing the raw key. |
| Request body exceeds `MaxRequestBodyBytes` | `413 Payload Too Large` | Returns `ProblemDetails` (`code: "idempotency_request_too_large"`). |
| First request with valid key | Handler status | Claims atomically, executes handler, captures up to `MaxResponseBytes`, and stores cacheable responses. |
| Concurrent duplicate while in-flight | `409 Conflict` | Returns `ProblemDetails` (`code: "idempotency_in_progress"`, `retryable: true`). |
| Same key reused with a different request hash | `422 Unprocessable Entity` | Returns `ProblemDetails` (`code: "idempotency_key_reused"`, `retryable: false`). |
| Retry after completed request | Stored status | Replays stored status code, `Content-Type`, allowlisted safe headers, body bytes, and `Idempotency-Replayed: true`. |
| Oversized response, `5xx`, `401`/`403`/`408`/`425`/`429`, or unhandled exception | Handler / error status | Streams the full response to the client (when applicable) and releases the in-flight claim so retries proceed. |

## Defaults & Security (Rule 14)

| Option | Default | Notes |
| --- | --- | --- |
| `HeaderName` | `"Idempotency-Key"` | Validated as an HTTP header token. |
| `ReplayedHeaderName` | `"Idempotency-Replayed"` | Set to `"true"` on replayed responses. |
| `Ttl` | `24 hours` | Retention for completed responses (max 7 days). |
| `InFlightTimeout` | `2 minutes` | Lease duration for in-flight claims (max 30 minutes) so crashed nodes do not strand keys. |
| `MaxKeyLength` | `255` | Allowed charset: ASCII `[A-Za-z0-9._~:-]+`. |
| `MaxResponseBytes` | `1 MiB` | `TeeCaptureStream` drops its buffer on overflow so responses are never buffered unboundedly. |
| `MaxRequestBodyBytes` | `10 MiB` | Guarded while streaming into `IncrementalHash`. |
| `RequiredByDefault` | `false` | Override per endpoint via `.RequireIdempotency(required: true)`. |
| `PartitionKeyResolver` | User ID / `anon` | Override to partition by tenant ID or API key hash. |

- **No raw keys or user IDs in storage or telemetry:** Scope hashes use length-prefixed SHA-256 digests so raw keys and partition values never appear in PostgreSQL, Redis, logs, traces, metrics, or error messages.
- **Fail-closed response header allowlist:** Only safe headers in `AllowedResponseHeaders` (`Location`, `ETag`, `Last-Modified`, `Content-Location`, `Content-Language`, `Content-Disposition`, `Cache-Control`, `Vary`, `X-Request-Id`, `X-Correlation-Id`) are stored and replayed. Sensitive headers (`Authorization`, `Proxy-Authorization`, `Cookie`, `Set-Cookie`, `X-Api-Key`, `X-Auth-Token`, `X-Csrf-Token`, `X-Xsrf-Token`, `WWW-Authenticate`, `Proxy-Authenticate`) are always stripped even if manually added to `AllowedResponseHeaders`.
- **Telemetry:** Emits spans on `KernDiagnostics.IdempotencySource` (`"Kern.Idempotency"`) with `kern.idempotency.driver`, `kern.idempotency.outcome`, and 16-char SHA-256 `kern.idempotency.key_hash`. Increments `kern.idempotency.requests` with bounded tags (`kern.idempotency.outcome`, `kern.idempotency.driver`) only.

## CLI Command

```bash
kern idempotency:prune
```

Deletes expired records from the configured `IIdempotencyStore` and rejects unknown arguments strictly (Rule 11).

## Related Guides

- [Redis Backplane Drivers](./redis.md)
- [Distributed Locks](./locks.md)
- [Upgrading](./upgrading.md)
