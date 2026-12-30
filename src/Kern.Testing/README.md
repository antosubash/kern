# Kern.Testing

Test-runner-agnostic integration testing helpers for Kern `.NET 11` monoliths.

## Features

- **`KernTestApp<TEntryPoint>`** — wraps `WebApplicationFactory<TEntryPoint>` with zero global mutable state, double-dispose safety, and an automatic `FakeTimeProvider` swap (`app.Time`).
- **Isolated PostgreSQL databases** — `options.UsePostgres(adminConnectionString)` provisions and drops a fresh `KernPostgresTestDatabase` per test app instance.
- **Provider-agnostic authentication** — `app.ActingAsAsync(userId, displayName, roles, claims)` mints real session cookies through ASP.NET Core's `IAuthenticationService.SignInAsync`.
- **Scoped fake assertions** — `app.Mail`, `app.Jobs`, `app.Storage`, and `app.Realtime` swap and inspect per-instance fakes for transactional mail, queued jobs (`RunPendingAsync`), object storage, and realtime broadcasts.
- **Inertia assertions** — `GetInertiaAsync`, `GetInertiaPartialAsync`, and `AssertInertiaAsync` validate `Vary: X-Inertia`, component name, URL, version, and props across both HTML and `X-Inertia: true` JSON responses.

## Example

```csharp
await using KernTestApp<Program> app = await KernTestApp<Program>.CreateAsync();
using HttpClient client = await app.ActingAsAsync("user-1", "Test User", roles: ["Admin"]);

using HttpResponseMessage response = await client.GetInertiaAsync("/tasks");
InertiaTestResponse page = await response.AssertInertiaAsync("Tasks");
Assert.True(page.HasProp("tasks"));
```

See the full guide at `docs/kern/testing.md`.
