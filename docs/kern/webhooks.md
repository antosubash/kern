# Webhooks

Kern provides signed incoming webhook verification and durable, SSRF-protected outgoing webhook delivery using zero additional packages.

## Incoming webhook verification

Register one or more named verification schemes on `KernWebhookPackage` (or via `AddKernWebhookVerification` + `UseKernWebhookBuffering` for incoming-only apps):

```csharp
options.Packages.Add(new KernWebhookPackage(webhooks =>
{
    webhooks.AddScheme("stripe", scheme =>
    {
        scheme.Secret = Environment.GetEnvironmentVariable("STRIPE_WEBHOOK_SECRET");
        scheme.PreviousSecret = Environment.GetEnvironmentVariable("STRIPE_WEBHOOK_PREVIOUS_SECRET");
        scheme.TimestampTolerance = TimeSpan.FromMinutes(5);
        scheme.ReplayProtection = true;
    });

    webhooks.AddScheme("github", scheme =>
    {
        scheme.Secret = Environment.GetEnvironmentVariable("GITHUB_WEBHOOK_SECRET");
        scheme.Format = WebhookSignatureFormat.HexWithSeparateTimestamp;
        scheme.SignatureHeaderName = "X-Hub-Signature-256";
        scheme.TimestampHeaderName = "X-Hub-Timestamp";
    });
}));
```

Attach `.VerifyWebhookSignature(scheme)` to any Minimal API endpoint:

```csharp
routes.MapPost("/webhooks/incoming", async (HttpContext httpContext, CancellationToken ct) =>
{
    // The raw body remains buffered and readable here after verification.
    return TypedResults.Ok(new { accepted = true });
})
.VerifyWebhookSignature("stripe");
```

Incoming requests are checked in order:
1. Bounded buffering before model binding (`KernWebhookBufferingMiddleware`), returning `413 Payload Too Large` when the body exceeds `MaxRequestBodyBytes`.
2. Strict signature and timestamp header parsing (rejecting missing, duplicated, malformed, or unknown parameters).
3. Tolerance check rejecting both expired and far-future timestamps.
4. Constant-time HMAC-SHA256 verification (`CryptographicOperations.FixedTimeEquals`) across active and rotated secrets.
5. Replay protection through `IIdempotencyStore` using SHA-256 hashed scope keys (`scheme + delivery ID` or `scheme + signature + payload hash`). Returning HTTP `5xx` releases the claim so sender retries succeed.

## Outgoing webhook delivery

Subscribe endpoints with `IWebhookStore` (`PostgresWebhookStore` when `PostgresConnectionString` is set, otherwise `InMemoryWebhookStore`):

```csharp
WebhookEndpointRecord endpoint = await store.CreateEndpointAsync(
    new WebhookEndpointRegistration(
        Url: "https://hooks.customer.example/events",
        Secret: endpointSecret,
        EventTypes: ["task.completed"]));
```

Dispatch events through `IKernWebhookDispatcher` (or stage atomically inside an EF Core transaction via `outbox.DispatchWebhookAsync(...)`):

```csharp
await webhooks.DispatchAsync(
    "task.completed",
    new { taskId = updated.Id, title = updated.Title, completed = true },
    dedupKey: $"task-completed:{updated.Id}",
    cancellationToken: ct);
```

Key behaviors:
- Signing secrets are encrypted at rest with ASP.NET Core Data Protection (`IDataProtectionProvider`) and are never included in `kern_jobs` payloads, `WebhookEndpointRecord`, delivery logs, responses, traces, or metrics.
- Delivery runs on `Kern.Jobs` workers (`WebhookDeliveryJob`), signing each attempt as `t=<unix>,v1=<hex>` in `X-Kern-Signature` alongside `X-Kern-Timestamp`, `X-Kern-Delivery-Id`, and `X-Kern-Event`.
- Transient failures (`408`, `429`, `5xx`, timeouts, network errors) retry with exponential backoff up to `MaxAttempts`.
- Consecutive failures are tracked transactionally per endpoint; reaching `AutoDisableThreshold` atomically disables the endpoint (`disabled_reason = "auto_disabled_max_failures"`).
- Delivery records store only metadata (status code, latency, sanitized error type), never raw payloads or remote response bodies.

## SSRF protection

Outgoing HTTP requests use a named `IHttpClientFactory` client backed by `WebhookSsrfGuard`:
- Requires `https://` by default (`AllowInsecureHttp` is opt-in only for local dev/tests).
- Disables automatic HTTP redirects (`AllowAutoRedirect = false`) and cookies (`UseCookies = false`).
- Resolves DNS inside `SocketsHttpHandler.ConnectCallback` and connects directly to the validated `IPAddress`, blocking loopback (`127.0.0.0/8`, `::1`), private (`10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`, `fc00::/7`), link-local / cloud metadata (`169.254.0.0/16`, `fe80::/10`), unspecified (`0.0.0.0/8`, `::`), CGNAT (`100.64.0.0/10`), multicast/reserved, Teredo, NAT64/6to4 embedded private ranges, and IPv4-mapped IPv6 variants (`::ffff:127.0.0.1`, `::ffff:169.254.169.254`, etc.).
- Blocked SSRF attempts disable the offending endpoint immediately without retrying.

## CLI commands

- `kern webhook:endpoints` — list registered endpoints with redacted URLs (no query strings or secrets).
- `kern webhook:status` — inspect recent delivery attempt summaries (no payloads or response bodies).

## Playground reference

`samples/Kern.Playground` wires `KernWebhookPackage` in `Bootstrap/AppOptions.cs`, maps `/api/webhooks/*` in `Routes/WebhookRoutes.cs`, dispatches `task.completed` when `PATCH /api/tasks/{id}` marks a task done, and covers the routes in `Verify/WebhookVerification.cs`.
