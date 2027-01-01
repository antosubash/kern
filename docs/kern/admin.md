# Operational Dashboard (`Kern.Admin`)

`Kern.Admin` is a first-party `IKernPackage` providing a zero-JavaScript Blazor SSR operational dashboard and JSON snapshot endpoint built on Kern's shared [Rule 16 UI conventions](ui-conventions.md).

## Installation & Fail-Closed Wiring

`KernAdminOptions.AuthorizationPolicy` defaults to `null`. **Startup fails closed** (`KernStartupException`) unless an explicit ASP.NET Core authorization policy is configured (Rules 10, 11, and 14).

```csharp
options.ConfigureServices = static services =>
{
    services.AddAuthorizationBuilder()
        .AddPolicy("KernAdmin", static policy => policy.RequireRole("Admin"));
};

options.Packages.Add(new KernAdminPackage(static admin =>
{
    admin.AuthorizationPolicy = "KernAdmin";
    admin.RoutePrefix = "/_kern/admin"; // default
    admin.Title = "Kern Playground Admin";
    admin.EnableSafeActions = true; // default
}));
```

## Endpoints

Under `RoutePrefix` (default `/_kern/admin`), every endpoint requires `AuthorizationPolicy` and sends `Cache-Control: no-store`:

| Method | Path | Purpose | Unauthenticated | Forbidden |
| --- | --- | --- | --- | --- |
| `GET` | `/_kern/admin` | Zero-JS Blazor SSR dashboard | `302 -> /login` (cookie) | `403` HTML page |
| `GET` | `/_kern/admin/api/snapshot` | Redacted JSON operational snapshot | `401` ProblemDetails | `403` ProblemDetails |
| `POST` | `/_kern/admin/actions/jobs/retry` | Retry one or all failed jobs (CSRF-protected, audited) | `401` ProblemDetails | `403` ProblemDetails |
| `POST` | `/_kern/admin/actions/jobs/forget` | Forget one or all failed jobs (CSRF-protected, audited) | `401` ProblemDetails | `403` ProblemDetails |
| `POST` | `/_kern/admin/actions/sessions/revoke` | Revoke an active session (CSRF-protected, audited) | `401` ProblemDetails | `403` ProblemDetails |
| `POST` | `/_kern/admin/actions/maintenance/toggle` | Toggle cluster-wide maintenance mode (CSRF-protected, audited) | `401` ProblemDetails | `403` ProblemDetails |
| `POST` | `/_kern/admin/actions/features/toggle` | Toggle a declared feature flag (CSRF-protected, audited) | `401` ProblemDetails | `403` ProblemDetails |

Setting `EnableSafeActions = false` omits all `POST` action endpoints and hides action buttons from the UI.

## CSRF & Input Validation

- Every safe `POST` action explicitly validates the ASP.NET Core antiforgery token via `IAntiforgery.ValidateRequestAsync(httpContext)` before reading form data. Missing or invalid tokens return `400 Bad Request`.
- Unknown form fields are refused with `400 Bad Request` (Rule 11).
- Successful actions use Post/Redirect/Get (`302` / `303`) with a visible status banner (`role="status"`).

## Secret Redaction (Rule 14)

`KernAdminSnapshotService` and `KernAdminRedactor` enforce strict allowlist projections across both HTML and JSON:

- **Routes & Health:** Methods, patterns, names, health status, duration, and redacted descriptions.
- **Queues & Failed Jobs:** Queue counts, job ID, type, queue, exception type, attempt count, timestamp, and redacted/truncated exception message. **Raw job payloads are never exposed.**
- **Batches & Chains:** Batch ID, redacted name, mode, status, job progress counts, and timestamps. **Job payloads and item error bodies are never exposed.**
- **Transactional Outbox:** Aggregate counts (`Pending`, `Delayed`, `Reserved`, `Dispatched`, `DeadLettered`) only. **Outbox payloads and deduplication keys are never exposed.**
- **Active Distributed Locks:** SHA-256 `NameHash`, monotonic fencing token, and acquisition/expiry timestamps only. **Raw lock names and owner tokens are never exposed.**
- **Webhook Endpoints:** Endpoint ID, scheme + host (`TargetHost`) only, enabled state, event count, consecutive failure count, and redacted disable reason. **Paths, query strings, signing secrets, and delivery payloads are never exposed.**
- **Workflows:** Run ID, workflow name, status, queue, timestamps, and redacted failure type/message. **Step outputs, input payloads, and approval tokens are never exposed.**
- **Active Sessions:** Session ID (`Guid` used for revocation), redacted user ID, and timestamps. **Session keys, SHA-256 session hashes, and cookie tickets are never exposed.**
- **Cache:** Driver name and active entry count only. **Cache keys and values are never exposed.**
- **Rate Limits:** Driver name and active window hit counts/timestamps labeled anonymously (`window #1`, `window #2`, ...). **Partition keys, IP addresses, and user IDs are never exposed.**
- **Verify Summary:** Latest report recorded in `IKernVerifyReportStore` (instance-scoped per host, no global static state) with redacted check messages.

## Customizing Styles

`Kern.Admin` serves `/vendor/kern-ui/kern-ui.css` and `/vendor/kern-admin/kern-admin.css` via `CompositeFileProvider`. Place files under `wwwroot/vendor/kern-ui/` or `wwwroot/vendor/kern-admin/` to override the embedded defaults.

## Options Reference (`KernAdminOptions`)

| Option | Default | Validation |
| --- | --- | --- |
| `RoutePrefix` | `"/_kern/admin"` | Starts with `/`, not `/`, no trailing `/`, no whitespace/control/query/fragment/`..` |
| `AuthorizationPolicy` | `null` | **Required**, non-whitespace, no control characters |
| `Title` | `"Kern Admin"` | Non-whitespace, max 120 chars |
| `EnableSafeActions` | `true` | Omits mutation endpoints when `false` |
| `MaxFailedJobs` | `50` | `1..500` |
| `MaxWorkflowRuns` | `50` | `1..500` |
| `MaxSessions` | `50` | `1..500` |
| `MaxRateLimitWindows` | `50` | `1..500` |
| `QueueNames` | `[]` | Each matches `^[a-z][a-z0-9:._-]*$` (default queue from `KernJobsOptions` is always included) |

## Verification Integration

In `Kern.Verify`, register `/_kern/admin` routes explicitly in the fail-closed Auth Matrix (see `samples/Kern.Playground/Verify/AdminVerifiers.cs`).
