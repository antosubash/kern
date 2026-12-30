# Testing Helpers (`Kern.Testing`)

`Kern.Testing` provides Laravel-style, test-runner-agnostic integration testing ergonomics on top of ASP.NET Core's `WebApplicationFactory<TEntryPoint>`. Every `KernTestApp<TEntryPoint>` instance owns its own `FakeTimeProvider`, subsystem fakes, recorders, and optional PostgreSQL test database — with **zero global or static mutable state** (Rule 9).

Failed assertions throw `KernAssertionException`, so `Kern.Testing` works identically with xUnit, NUnit, MSTest, or TUnit.

## Booting a Test App

```csharp
await using KernTestApp<Program> app = await KernTestApp<Program>.CreateAsync();
using HttpClient client = app.CreateClient();

using HttpResponseMessage response = await client.GetAsync(new Uri("/api/ping", UriKind.Relative), ct);
response.EnsureSuccessStatusCode();
```

By default, `KernTestApp<TEntryPoint>` swaps:

- `TimeProvider` → per-instance `FakeTimeProvider` (`app.Time`)
- `IMailTransport` / `IKernMailer` / `IKernMailTemplateRenderer` → recording fakes over `InMemoryMailTransport` (`app.Mail`)
- `IQueueDriver` → `RecordingQueueDriver` over `InMemoryQueueDriver` (`app.Jobs`)
- `IKernStorage` → `InMemoryStorage` preserving `KernStorageOptions` (`app.Storage`)
- `IRealtimeBackplane` → `RecordingRealtimeBackplane` over `InMemoryRealtimeBackplane` (`app.Realtime`)
- `IAuthSessionStore` and `IXmlRepository` → `InMemoryAuthSessionStore` and `InMemoryDataProtectionKeyRepository`

Toggle all fakes together or individually via `KernTestAppOptions`:

```csharp
await using KernTestApp<Program> app = await KernTestApp<Program>.CreateAsync(options =>
{
    options.UseFakes = false;
    options.UseFakeMail = true;
    options.StartTimeUtc = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    options.ConfigureEnvironment("Testing");
    options.ConfigureSettings(new Dictionary<string, string?>
    {
        ["FeatureFlags:Beta"] = "true",
    });
});
```

## Isolated PostgreSQL Databases

Use `options.UsePostgres(...)` to provision a dedicated `KernPostgresTestDatabase` per test app instance and automatically drop it on `DisposeAsync()` (Rule 21):

```csharp
await using KernTestApp<Program> app = await KernTestApp<Program>.CreateAsync(options =>
{
    options.UsePostgres(
        adminConnectionString,
        configureServices: static (services, connectionString) =>
        {
            services.RemoveAll<ITaskRepository>();
            services.AddKernPostgres<PlaygroundDbContext>(postgres => postgres.ConnectionString = connectionString);
            services.AddScoped<ITaskRepository, PostgresTaskRepository>();
        });
}, ct);

await using (AsyncServiceScope scope = app.Services.CreateAsyncScope())
{
    PlaygroundDbContext db = scope.ServiceProvider.GetRequiredService<PlaygroundDbContext>();
    await db.Database.MigrateAsync(ct);
}
```

`KernTestApp` passes the isolated connection string through per-host `IConfiguration` (`DATABASE_URL` and `ConnectionStrings:Default`) and `configureServices` without mutating process environment variables, so multiple database-backed test apps can run in parallel.

## Provider-Agnostic Authentication (`ActingAsAsync`)

`ActingAsAsync` mints a real session cookie through ASP.NET Core's `IAuthenticationService.SignInAsync` pipeline (exercising `Kern.Auth` ticket stores and Data Protection without hardcoding cookie internals):

```csharp
using HttpClient userClient = await app.ActingAsAsync(
    userId: "user-1",
    displayName: "Ada Lovelace",
    roles: ["Admin"],
    claims: [new Claim(ClaimTypes.Email, "ada@example.test")],
    cancellationToken: ct);

using HttpResponseMessage meResponse = await userClient.GetAsync(new Uri("/api/auth/me", UriKind.Relative), ct);
```

Cookie values and session keys are never echoed in exception messages (Rule 14).

## Scoped Fake Assertions

### Mail (`app.Mail`)

```csharp
app.Mail.AssertSent<TaskCreatedEmail>(record =>
    record.Message.Subject.Contains("Ship testing helpers", StringComparison.Ordinal));
app.Mail.AssertSentTo("tasks@kern.playground.local");
```

- `app.Mail.Messages` — all recorded sends (queued and direct), preserving rendered `TemplateType`.
- `app.Mail.DeliveredMessages` — messages actually delivered through `InMemoryMailTransport` (for example, after `app.Jobs.RunPendingAsync()`).
- `app.Mail.AssertNothingSent()` / `app.Mail.Clear()`.

### Jobs (`app.Jobs`)

```csharp
AuditTaskCreatedJob queued = app.Jobs.AssertQueued<AuditTaskCreatedJob>(job => job.Title == "Ship testing helpers");
int processed = await app.Jobs.RunPendingAsync(ct);
```

`RunPendingAsync` drains pending jobs across all registered queues using the real `KernQueueWorker.ProcessOnceAsync` pipeline inside fresh `AsyncServiceScope`s. Use `app.Jobs.AssertNothingQueued()` and `app.Jobs.Clear()` as needed.

### Storage (`app.Storage`)

```csharp
await app.Storage.AssertExistsAsync("notes/hello.txt", ct);
string content = await app.Storage.ReadStringAsync("notes/hello.txt", ct);
await app.Storage.AssertMissingAsync("notes/deleted.txt", ct);
```

### Realtime (`app.Realtime`)

```csharp
app.Realtime.AssertInvalidated("tasks");
app.Realtime.AssertBroadcast("tasks", "invalidate");
```

Also available: `app.Realtime.Messages`, `app.Realtime.AssertNothingBroadcast()`, and `app.Realtime.Clear()`.

## Inertia Assertions

`InertiaTestExtensions` works on both full HTML responses (`data-page="..."`) and `X-Inertia: true` JSON responses, verifying `Vary: X-Inertia`:

```csharp
using HttpResponseMessage initial = await client.GetAsync(new Uri("/tasks", UriKind.Relative), ct);
using InertiaTestResponse page = await initial.AssertInertiaAsync("Tasks", ct);
bool hasTasks = page.HasProp("tasks");

using HttpResponseMessage partial = await client.GetInertiaPartialAsync("/tasks", "Tasks", ["tips"], ct);
using InertiaTestResponse partialPage = await partial.AssertInertiaAsync("Tasks", ct);
string[] tips = partialPage.GetProp<string[]>("tips");
```

## Security & Failure Messages

Following Rule 14, `Kern.Testing` failure messages report only counts, component/channel/job/template names, and HTTP status codes — never cookie values, session hashes, tokens, email bodies, job payloads, or realtime payloads.
