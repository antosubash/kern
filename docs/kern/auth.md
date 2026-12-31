# Multi-Node Authentication, External OAuth/OIDC & API Tokens

`Kern.Auth` provides stateless, multi-node cookie authentication, external OAuth 2.0 / OpenID Connect login, revocable Personal Access / API Tokens, single-use email verification and password reset tokens, and session revocation built directly on ASP.NET Core's native primitives — Cookie Authentication, `ITicketStore`, Data Protection `IXmlRepository`, `OAuthHandler`, and `OpenIdConnectHandler`. Sessions, API token hashes, auth token hashes, and Data Protection keys are stored in PostgreSQL (`PostgresAuthSessionStore`, `PostgresApiTokenStore`, `PostgresAuthTokenStore`, `PostgresDataProtectionKeyRepository`) for horizontal scaling without sticky sessions, or in memory (`InMemoryAuthSessionStore`, `InMemoryApiTokenStore`, `InMemoryAuthTokenStore`, `InMemoryDataProtectionKeyRepository`) for tests and zero-config local development.

## Architecture

| Component | Role |
| --- | --- |
| Smart Policy Scheme (`Kern.Smart`) | Routes requests carrying an `Authorization` header to `Kern.ApiToken` and all other requests to `Kern.Cookie`, while keeping `Kern.Cookie` as the default sign-in/sign-out scheme. |
| ASP.NET Core Cookie Authentication (`Kern.Cookie`) | Issues and validates signed, encrypted session cookies using `HttpOnly` and configurable `SameSite` / `Secure` policies. |
| `ITicketStore` + `IAuthSessionStore` | Keeps only an opaque session key in the cookie; stores only its **SHA-256 hash** (`session_key_hash`) and serialized authentication ticket (`bytea`) server-side in PostgreSQL, Redis (`RedisAuthSessionStore` in `Kern.Redis`; see [Redis Backplane Drivers](./redis.md)), or memory. |
| External OAuth / OIDC (`AddOAuth`, `AddOpenIdConnect`) | Wires ASP.NET Core's built-in `OAuthHandler` and `OpenIdConnectHandler` (PKCE + Authorization Code) into `Kern.Cookie`, validating credentials/callback paths at startup, sanitizing redirects via `KernRedirectValidator`, and stamping a fresh `"kern:sid"` on every external sign-in to prevent session fixation. |
| Multi-Node API Tokens (`Kern.ApiToken` + `IApiTokenStore`) | Authenticates `Authorization: Bearer kern_pat_...` tokens across all nodes by looking up only `SHA-256(token)` in `kern_api_tokens`, atomically updating `last_used_at`, enforcing scopes (`RequireScope` / `RequireApiTokenScope`), and supporting immediate revocation. |
| Data Protection `IXmlRepository` | Persists Data Protection XML key rings in `kern_data_protection_keys` via pure synchronous ADO.NET (`PostgresDataProtectionKeyRepository`), enabling every web node to decrypt cookies issued by any other node with zero sync-over-async. |
| `IKernSessionManager` & `IKernApiTokenManager` | Coordinates session sign-in/sign-out/revocation (with cross-node SignalR disconnects) and API token creation (returning plaintext *once*), validation, listing, and revocation. |
| `Kern.Realtime` control channel (`_kern:control`) | Propagates `revoke:session` and `revoke:user` events over the shared `IRealtimeBackplane` so ending a login immediately terminates live SignalR connections on every node (Rule 15). |

`Kern.Auth` references `Microsoft.AspNetCore.App`, `Microsoft.AspNetCore.Authentication.OpenIdConnect` (`11.0.1`), `Kern.Core`, `Kern.Data`, and `Kern.Realtime`. It reuses ASP.NET Core's own Cookie, OAuth, OIDC, Authorization, and Data Protection APIs without custom crypto or rename wrappers (Rules 5 and 8).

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
| `EmailVerificationTokenLifetime` | `TimeSpan` | `24h` (`TimeSpan.FromHours(24)`) | Default lifetime for single-use email verification tokens issued by `IKernAuthTokenManager`. |
| `PasswordResetTokenLifetime` | `TimeSpan` | `1h` (`TimeSpan.FromHours(1)`) | Default lifetime for single-use password reset tokens issued by `IKernAuthTokenManager`. |
| `SlidingExpiration` | `bool` | `true` | Enables sliding expiration renewal when active sessions are accessed. |
| `RequireHttpsCookie` | `bool` | `false` | Forces `CookieSecurePolicy.Always` when `true` (set to `true` in HTTPS production environments). |
| `SameSite` | `SameSiteMode` | `SameSiteMode.Lax` | `SameSite` attribute applied to the session cookie. |

`KernAuthDefaults` also exposes `AuthenticationScheme` (`"Kern.Cookie"`), `SmartScheme` (`"Kern.Smart"`), `ApiTokenScheme` (`"Kern.ApiToken"`), `SessionIdClaimType` (`"kern:sid"`), `ApiTokenIdClaimType` (`"kern:tid"`), `ApiTokenScopeClaimType` (`"kern:scope"`), `WildcardScope` (`"*"`), `ApiTokenPrefix` (`"kern_pat_"`), `EmailVerifyTokenPrefix` (`"kern_ev_"`), `PasswordResetTokenPrefix` (`"kern_pr_"`), `InertiaHeader` (`"X-Inertia"`), and `InertiaLocationHeader` (`"X-Inertia-Location"`).

## External OAuth 2.0 & OpenID Connect Login

Register external providers directly inside `KernAuthOptions` using ASP.NET Core's built-in `OAuthHandler` (`AddOAuth`) and `OpenIdConnectHandler` (`AddOpenIdConnect`):

```csharp
options.Packages.Add(new KernAuthPackage(auth =>
{
    auth.PostgresConnectionString = databaseUrl;

    auth.AddOAuth("github", oauth =>
    {
        oauth.DisplayName = "GitHub";
        oauth.ClientId = Environment.GetEnvironmentVariable("GITHUB_CLIENT_ID") ?? string.Empty;
        oauth.ClientSecret = Environment.GetEnvironmentVariable("GITHUB_CLIENT_SECRET") ?? string.Empty;
        oauth.AuthorizationEndpoint = "https://github.com/login/oauth/authorize";
        oauth.TokenEndpoint = "https://github.com/login/oauth/access_token";
        oauth.UserInformationEndpoint = "https://api.github.com/user";
        oauth.Scopes.Add("read:user");
        // Escape hatch directly onto ASP.NET Core's native OAuthOptions (Rule 8):
        oauth.Configure = native => native.ClaimActions.MapJsonKey(ClaimTypes.NameIdentifier, "id");
    });

    auth.AddOpenIdConnect("entra", oidc =>
    {
        oidc.DisplayName = "Microsoft Entra";
        oidc.Authority = "https://login.microsoftonline.com/<tenant>/v2.0";
        oidc.ClientId = Environment.GetEnvironmentVariable("ENTRA_CLIENT_ID") ?? string.Empty;
        oidc.ClientSecret = Environment.GetEnvironmentVariable("ENTRA_CLIENT_SECRET") ?? string.Empty;
        oidc.Scopes.Add("email");
    });
}));
```

Initiate an external challenge using `KernRedirectValidator.CreateChallengeProperties`:

```csharp
routes.MapGet("/auth/{scheme}", (string scheme, string? returnUrl) =>
    Results.Challenge(KernRedirectValidator.CreateChallengeProperties(returnUrl, "/account"), [scheme]));
```

- **Aggregate startup validation (Rules 10 & 11):** `KernAuthValidator` validates every registered scheme name (rejecting reserved or duplicate schemes), `ClientId`, `ClientSecret` (never echoed in errors), endpoints/authority (enforcing HTTPS when `RequireHttpsMetadata` is `true` and rejecting embedded userinfo), `CallbackPath` (rejecting collisions with `LoginPath` or other providers), and scopes before the first request.
- **Session fixation & open-redirect protection:** On callback (`OnTicketReceived`), `Kern.Auth` strips any pre-existing `"kern:sid"` claim, stamps a fresh UUID v7 `"kern:sid"`, sanitizes `ReturnUri` through `KernRedirectValidator`, and signs the principal into `Kern.Cookie`.

## Multi-Node Personal Access / API Tokens

`IKernApiTokenManager` issues high-entropy `kern_pat_<64-hex>` tokens backed by `IApiTokenStore` (`PostgresApiTokenStore` or `InMemoryApiTokenStore`):

- **Hashed at rest, returned once (Rule 14):** Only `SHA-256(token)` is stored in `kern_api_tokens`. `CreateTokenAsync` returns `IssuedApiToken(Token, PlaintextToken)` once at creation time; listings, traces, logs, and error responses never include plaintext tokens or hashes.
- **Scopes & Authorization:**
  - `policy.RequireScope("tasks:read")` — allows interactive cookie sessions (`Kern.Cookie`) and API tokens (`Kern.ApiToken`) that carry `"tasks:read"` or `"*"`.
  - `policy.RequireApiTokenScope("tasks:write")` — requires an `Authorization: Bearer` API token with `"tasks:write"` or `"*"` (rejects cookie-only requests).
- **Bearer handling:** Requests carrying an `Authorization` header are routed by `Kern.Smart` to `Kern.ApiToken`. Valid tokens are verified on every request against `revoked_at` and `expires_at` via a read-only PostgreSQL `SELECT` fast-path, throttling `last_used_at` `UPDATE`s to once per 60 seconds (using PostgreSQL `now()`) to avoid row-lock contention on hot tokens. Expired, revoked, or malformed headers return `401 Unauthorized` with RFC 6750 `WWW-Authenticate: Bearer error="..."` without echoing header contents; missing scopes return `403 Forbidden` with `error="insufficient_scope"`.

## Email Verification & Password Reset Tokens

`IKernAuthTokenManager` issues single-use, time-bounded tokens (`kern_ev_<64-hex>` and `kern_pr_<64-hex>`) backed by `IAuthTokenStore` (`PostgresAuthTokenStore` or `InMemoryAuthTokenStore`):

- **Hashed & purpose-scoped at rest (Rules 12 & 14):** Only `SHA-256(token)` is persisted in `kern_auth_tokens`, constrained by `CHECK (purpose IN ('email_verify', 'password_reset'))`. `IssuedAuthToken.ToString()` redacts `PlaintextToken`, and `KernDiagnostics.AuthSource` / `AuthEvents` emit only the action name (never raw tokens, hashes, emails, or user IDs).
- **Atomic single-use consumption:** `ConsumeByHashAsync` executes `UPDATE kern_auth_tokens SET consumed_at = now() WHERE token_hash = @hash AND purpose = @purpose AND consumed_at IS NULL AND expires_at > now() RETURNING ...`, ensuring concurrent requests and cross-purpose replays cannot succeed.
- **Reissue invalidation:** Issuing a new token revokes any earlier active token for the same `(userId, purpose)`.
- **Password reset revocation (Rule 15):** `CompletePasswordResetAsync` atomically consumes the `password_reset` token, runs your `updatePasswordAsync(userId, ct)` callback, revokes any remaining active `password_reset` tokens for that user, and calls `IKernSessionManager.RevokeAllForUserAsync` to end all sessions and abort live SignalR connections across every web node.
- **Anti-enumeration & host-header safety:** Password reset request endpoints return a constant-shape `202 Accepted` response whether the email exists or not, integrate with `Kern.RateLimiting`, and construct emailed links from a configured base URL (`PUBLIC_BASE_URL`) rather than an untrusted `Host` header.

## Multi-Node PostgreSQL Schema & Storage

`PostgresAuthSchema` provisions all auth tables and indexes on demand with zero race conditions across booting nodes:

- **Lock-free DDL fast-path:** Both `EnsureAsync` (used by `PostgresAuthSessionStore`, `PostgresApiTokenStore`, and `PostgresAuthTokenStore`) and synchronous `Ensure` (used by `PostgresDataProtectionKeyRepository`) check `to_regclass(...) IS NOT NULL` for all ten schema objects *before* opening a transaction to avoid DDL `ShareLock` deadlocks under concurrent DML.
- **Advisory-locked creation:** Only when at least one object is missing does `PostgresAuthSchema` open a transaction, acquire `SELECT pg_advisory_xact_lock(739182648);` (distinct from queue `739182645`, workflow `739182646`, and AI session `739182647`), re-check `to_regclass(...)`, and create missing objects.
- **Authoritative database clock:** Production queries in `PostgresAuthSessionStore`, `PostgresApiTokenStore`, and `PostgresAuthTokenStore` evaluate expiration, creation, `last_seen_at`, `last_used_at`, `revoked_at`, and `consumed_at` using PostgreSQL `now()` so clock skew across web nodes cannot extend or prematurely expire credentials.
- **Pure synchronous `IXmlRepository`:** ASP.NET Core Data Protection calls `GetAllElements()` and `StoreElement(...)` synchronously. `PostgresDataProtectionKeyRepository` executes pure synchronous ADO.NET (`OpenConnection()`, `ExecuteReader()`, `ExecuteNonQuery()`) with zero `async`/`await` and zero sync-over-async.
- **Secret and ticket hygiene (Rule 14):** Raw cookie keys, API tokens, and auth tokens are never persisted — only their SHA-256 hashes (`session_key_hash`, `token_hash`). `ListActiveAsync` never selects tickets or hashes.
- **Connection validation:** All PostgreSQL constructors validate `connectionString` with `KernPostgresValidator.Validate` so malformed connection strings fail cleanly without leaking keys or passwords.

### Schema Objects

| Table / Index | Definition |
| --- | --- |
| `kern_auth_sessions` | `id uuid PRIMARY KEY`, `session_key_hash text NOT NULL UNIQUE`, `user_id text NOT NULL`, `ticket bytea NOT NULL`, `created_at timestamptz NOT NULL`, `last_seen_at timestamptz NOT NULL`, `expires_at timestamptz NOT NULL`, `revoked_at timestamptz NULL` with `fillfactor = 80`, `autovacuum_vacuum_scale_factor = 0.01`, `autovacuum_analyze_scale_factor = 0.01` |
| `ix_kern_auth_sessions_user_active` | `ON kern_auth_sessions (user_id, last_seen_at DESC) WHERE revoked_at IS NULL` |
| `ix_kern_auth_sessions_expires` | `ON kern_auth_sessions (expires_at)` |
| `kern_data_protection_keys` | `friendly_name text PRIMARY KEY`, `xml text NOT NULL`, `created_at timestamptz NOT NULL` |
| `kern_api_tokens` | `id uuid PRIMARY KEY`, `token_hash text NOT NULL UNIQUE`, `user_id text NOT NULL`, `name text NOT NULL`, `scopes text[] NOT NULL`, `created_at timestamptz NOT NULL`, `last_used_at timestamptz NULL`, `expires_at timestamptz NULL`, `revoked_at timestamptz NULL` with `fillfactor = 80`, `autovacuum_vacuum_scale_factor = 0.01`, `autovacuum_analyze_scale_factor = 0.01` |
| `ix_kern_api_tokens_user_active` | `ON kern_api_tokens (user_id, created_at DESC) WHERE revoked_at IS NULL` |
| `ix_kern_api_tokens_expires` | `ON kern_api_tokens (expires_at) WHERE expires_at IS NOT NULL` |
| `kern_auth_tokens` | `id uuid PRIMARY KEY`, `token_hash text NOT NULL UNIQUE`, `user_id text NOT NULL`, `purpose text NOT NULL CHECK (purpose IN ('email_verify', 'password_reset'))`, `created_at timestamptz NOT NULL`, `expires_at timestamptz NOT NULL`, `consumed_at timestamptz NULL` with `fillfactor = 80`, `autovacuum_vacuum_scale_factor = 0.01`, `autovacuum_analyze_scale_factor = 0.01` |
| `ix_kern_auth_tokens_user_purpose_active` | `ON kern_auth_tokens (user_id, purpose, created_at DESC) WHERE consumed_at IS NULL` |
| `ix_kern_auth_tokens_expires` | `ON kern_auth_tokens (expires_at)` |

## Cross-Node SignalR Revocation (Rule 15)

Rule 15 requires that **when a login ends, everything opened with it ends too** — including active SignalR connections connected to other web nodes:

1. On sign-in, `IKernSessionManager.SignInAsync` issues a session ID (`Guid`) and attaches it as the `kern:sid` claim (`KernAuthDefaults.SessionIdClaimType`) on the `ClaimsPrincipal`.
2. When a client connects to `KernRealtimeHub`, `KernRealtimeConnectionTracker` indexes the active `HubCallerContext` by both `userId` and `sessionId` (`kern:sid`).
3. On `SignOutAsync`, `RevokeSessionAsync(sessionId)`, or `RevokeAllForUserAsync(userId)` (also triggered automatically by `IKernAuthTokenManager.CompletePasswordResetAsync`):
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

After login or before issuing an external OAuth/OIDC challenge, always validate any caller-supplied `returnUrl` using `KernRedirectValidator` (`IsSafeLocalUrl`, `SanitizeReturnUrl`, `CreateChallengeProperties`). It accepts only safe local relative paths (starting with a single `/`, rejecting absolute URIs, scheme-relative `//host` URLs, backslashes, and control characters) and falls back to `"/"` when the input is blank or unsafe.

## CLI Commands

Calling `options.AddKernAuthCommands()` (or registering `KernAuthPackage`) registers five `IKernCommand` management commands:

| Command | Description |
| --- | --- |
| `auth:sessions` | Lists active session metadata (IDs, user IDs, timestamps — never cookie keys, hashes, or serialized tickets). Supports `--user` and `--limit`. |
| `auth:revoke` | Revokes a single session by ID or all active sessions for a user (`--user`) and publishes the corresponding `_kern:control` SignalR disconnect event. |
| `auth:prune` | Deletes revoked and expired rows from `kern_auth_sessions` (plus expired/revoked `kern_api_tokens` and expired/consumed `kern_auth_tokens`) and reports the number of pruned rows. |
| `auth:tokens` | Lists active API token metadata (IDs, user IDs, names, scopes, timestamps — never plaintext tokens or hashes). Supports `--user` and `--limit`. |
| `auth:token-revoke` | Revokes a single API token by ID (`<token-id>`) or all active API tokens for a user (`--user <user-id>`) immediately across all nodes. |

```bash
dotnet run --project samples/Kern.Playground -- auth:sessions
dotnet run --project samples/Kern.Playground -- auth:revoke <session-id-or-user-id>
dotnet run --project samples/Kern.Playground -- auth:prune
dotnet run --project samples/Kern.Playground -- auth:tokens [--user <user-id>] [--limit <n>]
dotnet run --project samples/Kern.Playground -- auth:token-revoke <token-id>
```

## Testing

- **Fast unit & integration tests:** Leave `PostgresConnectionString` as `null` to use `InMemoryAuthSessionStore`, `InMemoryApiTokenStore`, `InMemoryAuthTokenStore`, and `InMemoryDataProtectionKeyRepository` backed by `FakeTimeProvider`.
- **Shared PostgreSQL contract tests:** Run the same session, API token, and single-use auth token lifecycle, expiration, concurrency, cross-purpose rejection, revocation, `ListActiveAsync` metadata redaction, and bad-input tests against both in-memory and PostgreSQL stores using `KernPostgresTestDatabase` (one isolated database per test process) and `useClientClock = true` with `FakeTimeProvider`.
- **Cross-node verification:** Spin up two hosts sharing one `KernPostgresTestDatabase` (and `PostgresRealtimeBackplane`) to verify cookie decryption across nodes via `kern_data_protection_keys`, session and API token revocation reflected immediately on the sibling node, and SignalR socket termination via `_kern:control` (including on password reset).
- **Bad input & security coverage (Rule 20):** Test empty `Guid`, blank/whitespace hashes/names/scopes/user IDs, `limit < 1`, expired/revoked/consumed tokens, wrong scopes, cross-purpose token confusion, replay attempts, concurrent single-use races, malformed `Authorization` headers, external OAuth/OIDC startup validation, session fixation on external callback, anti-enumeration constant-shape responses, rate limiting, and open-redirect `returnUrl` values.

## Reference Example: `Kern.Playground` Auth, Sessions & API Tokens

`samples/Kern.Playground` includes an end-to-end Inertia React authentication, session management, email verification, password reset, and API token reference powered by `Kern.Auth`, `Kern.Mail`, `Kern.RateLimiting`, and `Kern.Realtime`:

- **Shared Inertia `auth` prop:** Every Inertia page receives `auth.user` (`id`, `email`, `name`, or `null` when signed out) and `auth.can.manageAccount`. `Home.tsx` renders an `Account` nav link when signed in and a `Sign in` link when signed out.
- **Demo account:** The login page hints the demo email `demo@kern.dev` without embedding or pre-filling a password in source code (Rule 14).
- **Private SignalR channel:** `Account.tsx` connects to `/_kern/realtime` and subscribes to `users:{userId}`, displaying a live status badge (`Connecting…`, `Connected`, `Reconnecting…`, or `Disconnected (session ended)`) and an alert banner if the connection closes after session revocation.

| Route | Behavior |
| --- | --- |
| `GET /login` | Renders the Inertia `Login` page (`appName`, `expired`, `returnUrl`, `demoEmail`). Shows an expiration banner when `expired=true`. |
| `POST /api/auth/login` | Accepts `{ email, password, returnUrl? }`, validates credentials, and returns `200 OK` with `{ user, sessionId }` (or `400`/`401` on invalid input). On success the client redirects to a validated local `returnUrl` (default `/account`). |
| `GET /account` | Renders the authenticated Inertia `Account` page (`appName`, `user`, `currentSessionId`, `privateChannel`, `realtimeHubPath`, `sessions`) listing active sessions with created, last-seen, and expiry timestamps. |
| `POST /api/auth/logout` | Signs out the current session (`{ signedOut: true }`) and returns the user to `/login`. |
| `POST /api/auth/email/verification-notification` | Authenticated, rate-limited (`auth-email-verify`). Queues a `VerifyEmailMessage` email via `IKernMailer` if unverified and returns constant-shape `202 Accepted` without leaking tokens or URLs. |
| `POST /api/auth/email/verify` | Anonymous, rate-limited (`auth-email-verify`). Consumes a single-use `email_verify` token (`{ token }`) and marks the user's email verified (`200 OK` or `400 Bad Request`). |
| `POST /api/auth/password/forgot` | Anonymous, rate-limited (`auth-password-reset`). Queues a `PasswordResetEmail` via `IKernMailer` when the account exists and always returns the same `202 Accepted` response shape (anti-enumeration). |
| `POST /api/auth/password/reset` | Anonymous, rate-limited (`auth-password-reset`). Consumes a single-use `password_reset` token (`{ token, newPassword }`), updates the password, invalidates remaining reset tokens, and revokes all sessions and SignalR connections (`200 OK` or `400 Bad Request`). |
| `DELETE /api/auth/sessions/{sessionId}` | Revokes a single session (`{ revoked: true, sessionId }`). Redirects to `/login` when revoking the current session, or reloads `sessions` via Inertia partial reload otherwise. |
| `POST /api/auth/sessions/revoke-all` | Revokes all active sessions for the signed-in user (`{ revokedCount }`), immediately ending live SignalR connections across nodes, and returns the user to `/login`. |
| `GET /api/auth/tokens` | Lists active API tokens for the signed-in user without secrets (requires `tokens:read` scope for API tokens). |
| `POST /api/auth/tokens` | Issues a new Personal Access Token (`{ name, scopes?, expiresInDays? }`), returning `201 Created` with `{ token, plaintextToken }` once (requires `tokens:write` scope for API tokens). |
| `DELETE /api/auth/tokens/{tokenId}` | Revokes an owned API token immediately across all nodes (requires `tokens:write` scope for API tokens). |
| `GET /api/tokens/verify` | Verifies cookie or `Authorization: Bearer` authentication with `tasks:read` scope, returning `{ userId, tokenId, scopes }`. |
| `GET /api/auth/security` | Authenticated. Returns `{ totpEnabled, remainingRecoveryCodes, totpConfirmedAt, stepUpFresh, authTime, passkeys }`. |
| `POST /api/auth/step-up` | Authenticated, rate-limited (`auth-login`). Re-authenticates with `{ password }`, rotates `kern:sid`, stamps fresh `auth_time`, and revokes the prior session. |
| `POST /api/auth/step-up/check` | Authenticated + `.RequireRecentAuthentication()`. Returns `200 OK` when fresh or `403` `step_up_required` when stale or bearer-authenticated. |
| `POST /api/auth/totp/enroll` | Authenticated + `.RequireRecentAuthentication()`, rate-limited (`auth-totp`). Generates a 20-byte CSPRNG TOTP secret, stores it encrypted via Data Protection, and returns `{ sharedSecretBase32, provisioningUri }`. |
| `POST /api/auth/totp/confirm` | Authenticated, rate-limited (`auth-totp`). Verifies `{ code }`, enables TOTP with replay prevention (`last_used_time_step`), returns one-time `{ recoveryCodes }`, and revokes all other sessions (Rule 15). |
| `POST /api/auth/totp/verify` | Authenticated, rate-limited (`auth-totp`). Verifies `{ code }` (rejecting replays within the drift window) and elevates the session with `amr = "totp"`. |
| `POST /api/auth/totp/recovery` | Authenticated, rate-limited (`auth-recovery`). Atomically consumes a one-time SHA-256-hashed recovery code and elevates the session with `amr = "recovery"`. |
| `POST /api/auth/totp/recovery/regenerate` | Authenticated + `.RequireRecentAuthentication()`, rate-limited (`auth-recovery`). Replaces recovery codes and returns the new plaintext codes once. |
| `DELETE /api/auth/totp` | Authenticated + `.RequireRecentAuthentication()`, rate-limited (`auth-totp`). Disables TOTP, deletes recovery codes, and revokes all other sessions (Rule 15). |
| `POST /api/auth/passkeys/register/options` | Authenticated + `.RequireRecentAuthentication()`, rate-limited (`auth-passkey`). Generates WebAuthn creation options via `PasskeyHandler<TUser>` and persists a single-use hashed challenge. |
| `POST /api/auth/passkeys/register` | Authenticated + `.RequireRecentAuthentication()`, rate-limited (`auth-passkey`). Atomically consumes the attestation challenge, verifies the credential, persists the passkey, and revokes all other sessions (Rule 15). |
| `POST /api/auth/passkeys/assert/options` | Anonymous, rate-limited (`auth-passkey`). Generates WebAuthn request options and persists a single-use hashed assertion challenge. |
| `POST /api/auth/passkeys/assert` | Anonymous, rate-limited (`auth-passkey`). Atomically consumes the challenge, verifies the assertion and monotonic `sign_count`, and signs in with `amr = "passkey"`. |
| `DELETE /api/auth/passkeys/{credentialId}` | Authenticated + `.RequireRecentAuthentication()`, rate-limited (`auth-passkey`). Removes an owned passkey and revokes all other sessions (Rule 15). |

## Two-Factor Authentication (TOTP & Recovery Codes), Passkeys & Step-Up Auth

`Kern.Auth` includes multi-node safe TOTP, one-time recovery codes, WebAuthn passkeys (built directly on ASP.NET Core 11's `PasskeyHandler<TUser>`), and step-up re-authentication with **zero new NuGet packages**:

- **TOTP (`IKernTwoFactorManager` / `ITwoFactorStore` / `TotpCrypto`):** RFC 4226 / RFC 6238 HMAC-SHA1 using `CryptographicOperations.FixedTimeEquals`, 20-byte CSPRNG secrets encrypted at rest with `IDataProtectionProvider` (`Kern.Auth.TotpSecret.v1`), and RFC 4648 Base32 `otpauth://totp/...` provisioning URIs. Replay within the ±1 drift window (`TotpAllowedDriftSteps`) is prevented atomically across nodes by updating `last_used_time_step` only when `last_used_time_step IS NULL OR last_used_time_step < @step`.
- **One-time recovery codes:** CSPRNG codes (`XXXX-XXXX-XXXX-XXXX`) stored exclusively as SHA-256 hashes in `kern_auth_recovery_codes` and consumed atomically on first use (`consumed_at IS NULL`). Plaintext codes are returned once on enable or regenerate and redacted from `ToString()`, logs, and telemetry (Rule 14).
- **Passkeys / WebAuthn (`IKernPasskeyManager` / `IPasskeyStore` / `IPasskeyChallengeStore`):** Delegates attestation and assertion verification directly to `Microsoft.AspNetCore.Identity.PasskeyHandler<TUser>`. Challenges are stored only as `SHA-256(challengeHandle)` in `kern_auth_passkey_challenges` with TTL and atomic single-use consumption (`purpose IN ('attestation', 'assertion')`). Sign counters update atomically in `kern_auth_passkeys` (`0 -> 0` permitted; otherwise `new_sign_count > stored_sign_count`).
- **Step-up re-authentication & Rule 15 revocation:** `IKernSessionManager.SignInAsync` stamps a fresh `auth_time` claim (Unix epoch seconds). `.RequireRecentAuthentication(TimeSpan? maxAge)` returns `403 Forbidden` with `error: "step_up_required"` when `auth_time` is missing, stale, or the request uses an API bearer token. `ElevateSessionAsync` rotates `kern:sid`, refreshes `auth_time` / `amr`, and revokes the prior session. Enrolling or removing TOTP or a passkey invokes `RevokeOtherForUserAsync` to revoke all other active sessions and abort their SignalR connections across every node.
- **Additive PostgreSQL schema (`PostgresMfaSchema`):** Provisions `kern_auth_totp`, `kern_auth_recovery_codes`, `kern_auth_passkeys`, and `kern_auth_passkey_challenges` via a lock-free `to_regclass(...)` fast-path and advisory lock **`739182659`**, leaving `kern_auth_sessions` and advisory lock `739182648` untouched. `auth:prune` also deletes expired and consumed passkey challenges.

| `KernAuthOptions` Property | Type | Default | Description |
| --- | --- | --- | --- |
| `TotpIssuer` | `string` | `"Kern"` | Issuer label placed in `otpauth://totp/...` provisioning URIs. |
| `TotpAllowedDriftSteps` | `int` | `1` | Allowed 30-second clock drift steps on each side (`0..2`). |
| `RecoveryCodeCount` | `int` | `10` | Number of one-time recovery codes generated (`1..32`). |
| `PasskeyChallengeLifetime` | `TimeSpan` | `5m` | TTL for server-side single-use WebAuthn challenges (`> 0` and `<= 30m`). |
| `PasskeyServerDomain` | `string?` | `null` | Optional bare RP ID hostname; when `null`, derived from request host. |
| `ConfigurePasskeys` | `Action<IdentityPasskeyOptions>?` | `null` | Escape hatch directly onto ASP.NET Core 11's native `IdentityPasskeyOptions`. |

