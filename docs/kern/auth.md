# Multi-Node Authentication & Sessions

`Kern.Auth` provides stateless, multi-node cookie authentication and session revocation built directly on ASP.NET Core's native primitives — Cookie Authentication, `ITicketStore`, and Data Protection `IXmlRepository` — with **zero new NuGet packages**. Sessions and Data Protection keys are stored in PostgreSQL (`PostgresAuthSessionStore`, `PostgresDataProtectionKeyRepository`) for horizontal scaling without sticky sessions, or in memory (`InMemoryAuthSessionStore`, `InMemoryDataProtectionKeyRepository`) for tests and zero-config local development.

## Architecture

| Component | Role |
| --- | --- |
| ASP.NET Core Cookie Authentication (`Kern.Cookie`) | Issues and validates signed, encrypted session cookies using `HttpOnly` and configurable `SameSite` / `Secure` policies. |
| `ITicketStore` + `IAuthSessionStore` | Keeps only an opaque session key in the cookie; stores only its **SHA-256 hash** (`session_key_hash`) and serialized authentication ticket (`bytea`) server-side in PostgreSQL or memory. |
| Data Protection `IXmlRepository` | Persists Data Protection XML key rings in `kern_data_protection_keys` via pure synchronous ADO.NET (`PostgresDataProtectionKeyRepository`), enabling every web node to decrypt cookies issued by any other node with zero sync-over-async. |
| `IKernSessionManager` | Coordinates sign-in, sign-out, single-session revocation, revoke-all-for-user, and active session listings while fanning out SignalR disconnects across the cluster. |
| `Kern.Realtime` control channel (`_kern:control`) | Propagates `revoke:session` and `revoke:user` events over the shared `IRealtimeBackplane` so ending a login immediately terminates live SignalR connections on every node (Rule 15). |

**Zero extra dependencies:** `Kern.Auth` references only `Microsoft.AspNetCore.App`, `Kern.Core`, `Kern.Data`, and `Kern.Realtime`. It reuses ASP.NET Core's own Cookie Authentication and Data Protection APIs without custom crypto, custom JWT stacks, or rename wrappers (Rules 5 and 8).

## Wiring in `Bootstrap/AppOptions.cs`

Register services with `AddKernAuth`, add the middleware with `UseKernAuth()` **before** `UseKernInertia()` and `MapKernRealtime()`, and register CLI commands with `AddKernAuthCommands()`:

```csharp
using Kern.Auth;
using Kern.Core;
using Kern.Inertia;
using Kern.Realtime;

string? databaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");

KernOptions options = new()
{
    ConfigureServices = services =>
    {
        services.AddKernRealtime(realtime =>
        {
            realtime.PostgresConnectionString = databaseUrl;
            // Register public and authenticated channels...
        });

        services.AddKernAuth(auth =>
        {
            auth.PostgresConnectionString = databaseUrl;
            auth.ApplicationName = "MyApp";
            auth.CookieName = "__kern_session";
            auth.LoginPath = "/login";
            auth.ApiPrefix = "/api";
            auth.SessionLifetime = TimeSpan.FromDays(14);
            auth.SlidingExpiration = true;
            auth.RequireHttpsCookie = true;
            auth.SameSite = SameSiteMode.Lax;
        });

        services.AddKernInertia();
    },
    ConfigureMiddleware = app =>
    {
        app.UseKernAuth();
        app.UseKernInertia();
    },
    ConfigureEndpoints = app =>
    {
        app.MapKernRealtime();
    },
};

options.AddKernAuthCommands();
```

**Middleware ordering matters:** `app.UseKernAuth()` must run **before** `app.UseKernInertia()` and `app.MapKernRealtime()` so authenticated `HttpContext.User` claims (including `kern:sid`) are populated before Inertia renders props or SignalR authorizes and tracks hub connections.

When using compile-time packages (`options.Packages`), register `KernAuthPackage` **before** `KernRealtimePackage` and `KernInertiaPackage`:

```csharp
using Kern.Auth;
using Kern.Core;
using Kern.Inertia;
using Kern.Realtime;

string? rawDatabaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");
string? databaseUrl = string.IsNullOrWhiteSpace(rawDatabaseUrl) ? null : rawDatabaseUrl;

KernOptions options = new();

options.Packages.Add(new KernAuthPackage(auth =>
{
    auth.PostgresConnectionString = databaseUrl;
    auth.ApplicationName = "MyApp";
}));

options.Packages.Add(new KernRealtimePackage(realtime =>
{
    realtime.PostgresConnectionString = databaseUrl;
    // Register public and authenticated channels...
}));

options.Packages.Add(new KernInertiaPackage());
```

`KernAuthPackage` registers `AddKernAuth`, runs `UseKernAuth()`, and installs `auth:sessions`, `auth:revoke`, and `auth:prune`.

When `PostgresConnectionString` is set, `AddKernAuth` registers `PostgresAuthSessionStore` and `PostgresDataProtectionKeyRepository`. When it is `null`, it registers `InMemoryAuthSessionStore` and `InMemoryDataProtectionKeyRepository` for tests and zero-config local development.

## `IKernSessionManager` Signatures

```csharp
public interface IKernSessionManager
{
    Task<Guid> SignInAsync(
        HttpContext httpContext,
        ClaimsPrincipal principal,
        AuthenticationProperties? properties = null,
        CancellationToken cancellationToken = default);

    Task SignOutAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken = default);

    Task<bool> RevokeSessionAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default);

    Task<int> RevokeAllForUserAsync(
        string userId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AuthSessionSummary>> ListActiveSessionsAsync(
        string? userId = null,
        int limit = 50,
        CancellationToken cancellationToken = default);
}
```

**Note on `SignInAsync`:** The third parameter is `AuthenticationProperties? properties = null`, not `CancellationToken`. Pass `cancellationToken:` by name when omitting `properties` to avoid `CS1503`:

```csharp
Guid sessionId = await sessionManager.SignInAsync(
    httpContext,
    principal,
    cancellationToken: cancellationToken);
```

`AuthSessionSummary` exposes `SessionId`, `UserId`, `CreatedAt`, `LastSeenAt`, `ExpiresAt`, and `RevokedAt` (never cookie keys, hashes, or serialized tickets).

## Configuration (`KernAuthOptions`)

| Property | Type | Default | Description |
| --- | --- | --- | --- |
| `PostgresConnectionString` | `string?` | `null` | When set, stores auth sessions and Data Protection keys in PostgreSQL for stateless multi-node scaling; when `null`, uses in-memory stores. |
| `ApplicationName` | `string` | `"Kern"` | Data Protection application discriminator shared across nodes so cookies decrypt identically on every instance. |
| `CookieName` | `string` | `"__kern_session"` | Name of the opaque session cookie (`KernAuthDefaults.DefaultCookieName`). |
| `LoginPath` | `string` | `"/login"` | Redirect destination for expired or unauthenticated HTML and Inertia requests (`KernAuthDefaults.DefaultLoginPath`). |
| `ApiPrefix` | `string` | `"/api"` | Path prefix treated as API endpoints returning HTTP status codes instead of redirects (`KernAuthDefaults.DefaultApiPrefix`). |
| `SessionLifetime` | `TimeSpan` | `14d` (`TimeSpan.FromDays(14)`) | Session lifetime applied when creating and renewing session tickets. |
| `SlidingExpiration` | `bool` | `true` | Enables sliding expiration renewal when active sessions are accessed. |
| `RequireHttpsCookie` | `bool` | `false` | Forces `CookieSecurePolicy.Always` when `true` (set to `true` in HTTPS production environments). |
| `SameSite` | `SameSiteMode` | `SameSiteMode.Lax` | `SameSite` attribute applied to the session cookie. |

`KernAuthDefaults` also exposes `AuthenticationScheme` (`"Kern.Cookie"`), `SessionIdClaimType` (`"kern:sid"`), `InertiaHeader` (`"X-Inertia"`), and `InertiaLocationHeader` (`"X-Inertia-Location"`).

## Multi-Node PostgreSQL Schema & Storage

`PostgresAuthSchema` provisions both auth tables and indexes on demand with zero race conditions across booting nodes:

- **Lock-free DDL fast-path:** Both `EnsureAsync` (used by `PostgresAuthSessionStore`) and synchronous `Ensure` (used by `PostgresDataProtectionKeyRepository`) check `to_regclass(...) IS NOT NULL` for all four schema objects *before* opening a transaction to avoid DDL `ShareLock` deadlocks under concurrent DML.
- **Advisory-locked creation:** Only when at least one object is missing does `PostgresAuthSchema` open a transaction, acquire `SELECT pg_advisory_xact_lock(739182648);` (distinct from queue `739182645`, workflow `739182646`, and AI session `739182647`), re-check `to_regclass(...)`, and create missing objects.
- **Authoritative database clock:** Production queries in `PostgresAuthSessionStore` evaluate expiration, creation, `last_seen_at`, and `revoked_at` using PostgreSQL `now()` so clock skew across web nodes cannot extend or prematurely expire sessions.
- **Pure synchronous `IXmlRepository`:** ASP.NET Core Data Protection calls `GetAllElements()` and `StoreElement(...)` synchronously. `PostgresDataProtectionKeyRepository` executes pure synchronous ADO.NET (`OpenConnection()`, `ExecuteReader()`, `ExecuteNonQuery()`) with zero `async`/`await` and zero sync-over-async.
- **Secret and ticket hygiene (Rule 14):** Raw cookie keys are never persisted — only their SHA-256 hash (`session_key_hash`). `ListActiveAsync` selects only `id, user_id, created_at, last_seen_at, expires_at, revoked_at` and never selects `ticket` or `session_key_hash`.
- **Connection validation:** Both PostgreSQL constructors validate `connectionString` with `KernPostgresValidator.Validate` so malformed connection strings fail cleanly without leaking keys or passwords.

### Schema Objects

| Table / Index | Definition |
| --- | --- |
| `kern_auth_sessions` | `id uuid PRIMARY KEY`, `session_key_hash text NOT NULL UNIQUE`, `user_id text NOT NULL`, `ticket bytea NOT NULL`, `created_at timestamptz NOT NULL`, `last_seen_at timestamptz NOT NULL`, `expires_at timestamptz NOT NULL`, `revoked_at timestamptz NULL` with `fillfactor = 80`, `autovacuum_vacuum_scale_factor = 0.01`, `autovacuum_analyze_scale_factor = 0.01` |
| `ix_kern_auth_sessions_user_active` | `ON kern_auth_sessions (user_id, last_seen_at DESC) WHERE revoked_at IS NULL` |
| `ix_kern_auth_sessions_expires` | `ON kern_auth_sessions (expires_at)` |
| `kern_data_protection_keys` | `friendly_name text PRIMARY KEY`, `xml text NOT NULL`, `created_at timestamptz NOT NULL` |

## Cross-Node SignalR Revocation (Rule 15)

Rule 15 requires that **when a login ends, everything opened with it ends too** — including active SignalR connections connected to other web nodes:

1. On sign-in, `IKernSessionManager.SignInAsync` issues a session ID (`Guid`) and attaches it as the `kern:sid` claim (`KernAuthDefaults.SessionIdClaimType`) on the `ClaimsPrincipal`.
2. When a client connects to `KernRealtimeHub`, `KernRealtimeConnectionTracker` indexes the active `HubCallerContext` by both `userId` and `sessionId` (`kern:sid`).
3. On `SignOutAsync`, `RevokeSessionAsync(sessionId)`, or `RevokeAllForUserAsync(userId)`:
   - The session row(s) are marked `revoked_at = now()` in PostgreSQL.
   - `IKernRealtimeRevoker` publishes `revoke:session` or `revoke:user` to the internal `_kern:control` channel on `IRealtimeBackplane`.
4. `KernRealtimeBridgeService` on **every** node consumes `_kern:control` messages and calls `KernRealtimeConnectionTracker.AbortSession(sessionId)` or `AbortUser(userId)`, immediately aborting matching sockets across the entire cluster.

## Expired-Login & Access-Denied Protocol (Rule 16)

`Kern.Auth` standardizes unauthenticated (`OnRedirectToLogin`) and forbidden (`OnRedirectToAccessDenied`) responses across API, Inertia, and server-rendered HTML requests:

| Request Type | Unauthenticated / Expired | Access Denied |
| --- | --- | --- |
| API (`path` starts with `ApiPrefix`, default `/api`) | `401 Unauthorized` (no redirect) | `403 Forbidden` (no redirect) |
| Inertia (`X-Inertia: true`) | `409 Conflict` with `X-Inertia-Location: {LoginPath}?expired=1` (triggers full client reload to login) | `403 Forbidden` |
| HTML / Blazor SSR | `302 Found` to `{LoginPath}?returnUrl=...` (validated via `KernRedirectValidator`) | `403 Forbidden` |

## Open-Redirect Protection (`KernRedirectValidator`)

After login, always validate any caller-supplied `returnUrl` using `KernRedirectValidator` before issuing a redirect. It accepts only safe local relative paths (starting with a single `/`, rejecting absolute URIs, scheme-relative `//host` URLs, backslashes, and control characters) and falls back to `"/"` when the input is blank or unsafe.

## CLI Commands

Calling `options.AddKernAuthCommands()` registers three `IKernCommand` management commands:

| Command | Description |
| --- | --- |
| `auth:sessions` | Lists active session metadata (IDs, user IDs, timestamps — never cookie keys, hashes, or serialized tickets). Supports optional user filtering. |
| `auth:revoke` | Revokes a single session by ID or all active sessions for a user and publishes the corresponding `_kern:control` SignalR disconnect event. |
| `auth:prune` | Deletes revoked and expired rows from `kern_auth_sessions` and reports the number of pruned rows. |

```bash
dotnet run --project samples/Kern.Playground -- auth:sessions
dotnet run --project samples/Kern.Playground -- auth:revoke <session-id-or-user-id>
dotnet run --project samples/Kern.Playground -- auth:prune
```

## Testing

- **Fast unit & integration tests:** Leave `PostgresConnectionString` as `null` to use `InMemoryAuthSessionStore` and `InMemoryDataProtectionKeyRepository` backed by `FakeTimeProvider`.
- **Shared PostgreSQL contract tests:** Run the same session lifecycle, expiration, revocation, `ListActiveAsync` metadata redaction, and bad-input tests against both `InMemoryAuthSessionStore` and `PostgresAuthSessionStore` using `KernPostgresTestDatabase` (one isolated database per test process) and `useClientClock = true` with `FakeTimeProvider`.
- **Cross-node verification:** Spin up two hosts sharing one `KernPostgresTestDatabase` (and `PostgresRealtimeBackplane`) to verify cookie decryption across nodes via `kern_data_protection_keys`, session revocation reflected immediately on the sibling node, and SignalR socket termination via `_kern:control`.
- **Bad input coverage (Rule 20):** Test empty `Guid`, blank/whitespace hashes and user IDs, empty ticket arrays, `limit < 1`, malformed/open-redirect `returnUrl` values, and unauthenticated API vs Inertia vs HTML requests.

## Reference Example: `Kern.Playground` Auth & Session Management

`samples/Kern.Playground` includes an end-to-end Inertia React authentication and session management reference powered by `Kern.Auth` and `Kern.Realtime`:

- **Shared Inertia `auth` prop:** Every Inertia page receives `auth.user` (`id`, `email`, `name`, or `null` when signed out) and `auth.can.manageAccount`. `Home.tsx` renders an `Account` nav link when signed in and a `Sign in` link when signed out.
- **Demo account:** The login page hints the demo email `demo@kern.dev` without embedding or pre-filling a password in source code (Rule 14).
- **Private SignalR channel:** `Account.tsx` connects to `/_kern/realtime` and subscribes to `users:{userId}`, displaying a live status badge (`Connecting…`, `Connected`, `Reconnecting…`, or `Disconnected (session ended)`) and an alert banner if the connection closes after session revocation.

| Route | Behavior |
| --- | --- |
| `GET /login` | Renders the Inertia `Login` page (`appName`, `expired`, `returnUrl`, `demoEmail`). Shows an expiration banner when `expired=true`. |
| `POST /api/auth/login` | Accepts `{ email, password, returnUrl? }`, validates credentials, and returns `200 OK` with `{ user, sessionId }` (or `400`/`401` on invalid input). On success the client redirects to a validated local `returnUrl` (default `/account`). |
| `GET /account` | Renders the authenticated Inertia `Account` page (`appName`, `user`, `currentSessionId`, `privateChannel`, `realtimeHubPath`, `sessions`) listing active sessions with created, last-seen, and expiry timestamps. |
| `POST /api/auth/logout` | Signs out the current session (`{ signedOut: true }`) and returns the user to `/login`. |
| `DELETE /api/auth/sessions/{sessionId}` | Revokes a single session (`{ revoked: true, sessionId }`). Redirects to `/login` when revoking the current session, or reloads `sessions` via Inertia partial reload otherwise. |
| `POST /api/auth/sessions/revoke-all` | Revokes all active sessions for the signed-in user (`{ revokedCount }`), immediately ending live SignalR connections across nodes, and returns the user to `/login`. |
