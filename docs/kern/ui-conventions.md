# Rule 16 Shared UI Conventions

Per **Rule 16**, Kern settles shared UI conventions once in `Kern.Core` (`Kern.Core.UI`) so every first-party package and application that renders HTML pages shares the same theme tokens, localization, time zones, mobile breakpoints, expired-login handling, and conflict messages.

## Shared Stylesheet & Tokens

`KernUiPackage` (or `app.UseKernUi()`, called automatically by `KernAdminPackage`) embeds and serves `/vendor/kern-ui/kern-ui.css` via `CompositeFileProvider`. Applications can override it by placing a replacement file at `wwwroot/vendor/kern-ui/kern-ui.css`.

### Light & Dark Theme Tokens (`KernUiTokens`)

All colors support both `@media (prefers-color-scheme: dark)` and explicit `[data-theme="dark"]` / `[data-theme="light"]` overrides while maintaining >= 4.5:1 text contrast:

| Token | Constant | Role |
| --- | --- | --- |
| `--kern-bg` | `KernUiTokens.Background` | Page background |
| `--kern-surface` | `KernUiTokens.Surface` | Cards, headers, footers |
| `--kern-surface-subtle` | `KernUiTokens.SurfaceSubtle` | Table headers, secondary buttons, subtle boxes |
| `--kern-text` | `KernUiTokens.Text` | Primary foreground text |
| `--kern-text-muted` | `KernUiTokens.TextMuted` | Secondary text (still >= 4.5:1) |
| `--kern-border` | `KernUiTokens.Border` | Hairline borders |
| `--kern-accent` | `KernUiTokens.Accent` | Primary links, brand badge, primary button |
| `--kern-accent-hover` | `KernUiTokens.AccentHover` | Hover state for primary button |
| `--kern-accent-contrast` | `KernUiTokens.AccentContrast` | Text on accent background |
| `--kern-focus` | `KernUiTokens.Focus` | Visible `:focus-visible` outline (`3px`) |
| `--kern-success-bg` / `--kern-success-text` | `SuccessBackground` / `SuccessText` | Healthy / completed / passed states |
| `--kern-warning-bg` / `--kern-warning-text` | `WarningBackground` / `WarningText` | Pending / sleeping / degraded states |
| `--kern-danger-bg` / `--kern-danger-text` | `DangerBackground` / `DangerText` | Failed / unhealthy / destructive actions |
| `--kern-info-bg` / `--kern-info-text` | `InfoBackground` / `InfoText` | Informational / running states |

## Responsive Breakpoints & Touch Targets (`KernUiConventions`)

- **Phone:** `360px` (`PhoneBreakpointPx`) — single-column flow, zero horizontal page overflow, touch enabled.
- **Tablet:** `640px` (`40rem`, `TabletBreakpointPx`) — left icon rail (`5.75rem`) and expanded container padding.
- **Desktop:** `1024px` (`64rem`, `DesktopBreakpointPx`) — grouped sidebar (`15.5rem`) and two-column panels.
- **Touch targets:** Minimum `44px` (`MinTouchTargetPx`), recommended `48px` on phones (`RecommendedTouchTargetPx`). See `docs/design.md` for all 22 design rules.
- **Wide tables:** Always wrap tables in `.kern-table-wrapper` (`overflow-x: auto`, `role="region"`, `tabindex="0"`) so wide data scrolls inside its own box instead of overflowing the viewport.
- **Long unbroken strings:** Apply `.kern-wrap` (`overflow-wrap: anywhere`) to titles, route patterns, IDs, and diagnostic text.

## Localization & Time Zones (`KernUiContext`)

`KernUiContext` is an immutable per-request context (Rule 9) exposing:

- `Culture` (`CultureInfo.CurrentUICulture`) — bound to `<html lang="@ui.Culture.TwoLetterISOLanguageName">` and number/date formatting.
- `TimeZone` (`TimeZoneInfo`) — resolved with strict validation in order:
  1. Claim `"kern:tz"` (`KernUiConventions.TimeZoneClaimType`)
  2. Cookie `"kern.tz"` (`KernUiConventions.TimeZoneCookieName`)
  3. Request header `"X-Kern-Timezone"` (`KernUiConventions.TimeZoneHeaderName`, single header value only)
  4. Safe fallback to `UTC` if missing, blank, oversized (> 64 chars), containing whitespace/control characters, or unrecognized (never throws).
- `FormatTimestamp(DateTimeOffset)` / `FormatTimestampWithZone(DateTimeOffset)` — converts to the resolved time zone and formats using `Culture`.

Use `KernUiContext.FromHttpContext(httpContext)` directly in Minimal API handlers (zero `IHttpContextAccessor` overhead), or inject `IKernUiContextAccessor` / `KernUiContext` when `KernUiPackage` / `services.AddKernUi()` is registered.

## Expired Logins

- **JSON API endpoints:** `401 Unauthorized` (ProblemDetails where appropriate).
- **Inertia requests (`X-Inertia: true`):** `409 Conflict` with `X-Inertia-Location: /login?expired=1`.
- **HTML browser navigation:** `302 Found` redirect to `/login?returnUrl=...` (sanitized via `KernRedirectValidator`).

## Optimistic Concurrency & Conflict Messages (`KernConflictProblem`)

Use `KernConflictProblem.Create(...)` to return standardized HTTP `409 Conflict` ProblemDetails with `type: "https://kern.dev/problems/conflict"`, `code: "conflict"`, `retryable: true`, and optional `resource`, `expectedVersion`, and `actualVersion` extensions.

## Packages Reusing Rule 16

- `samples/Kern.Playground` (`/ssr` page and `wwwroot/css/kern.css` alias `--kern-*` tokens and use `KernUiContext`).
- `Kern.Contrib.Admin` in [`antosubash/kern-contrib`](https://github.com/antosubash/kern-contrib) (`/_kern/admin` dashboard and access-denied page load `/vendor/kern-ui/kern-ui.css` and format timestamps with `KernUiContext`).

## Stateless Multi-Node Flash Messages (`IKernFlash` & `KernFlashBanner`)

`AddKernUi()` registers scoped `IKernFlash` (`CookieKernFlash`), backed by a Data Protection–encrypted (`Kern.UI.Flash.v1`), `HttpOnly`, `SameSite=Lax`, size-capped (`2 KB`, max 5 messages) cookie (`__Kern.Flash`) so Post → Redirect → Get status messages survive redirects across any web node without sticky sessions or database round-trips:

- **Queue before redirecting:** `flash.Success("Task created."); return Results.Redirect("/tasks");`
- **Blazor SSR:** Consume via `flash.Consume()` and render `<KernFlashBanner Messages="@FlashMessages" />` styled with `/vendor/kern-ui/kern-ui.css` alert tokens (`role="status"` / `role="alert"`).
- **Inertia v3:** Register `registrar.ShareFlash()` in `Bootstrap/AppOptions.cs` to expose consumed messages under `props.flash`.
- **Tampered/expired cookies:** Cleared safely on read without throwing unhandled exceptions (Rule 20).
