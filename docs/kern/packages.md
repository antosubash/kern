# Packages & Extensibility

Kern extends applications through **explicit, compile-time packages** modeled on Laravel Go (`laravel/go-framework`). A Kern package is an ordinary NuGet package or class library containing a type that implements `IKernPackage`. Applications install packages in one place — `Bootstrap/AppOptions.cs` — with zero reflection scanning, zero global mutable state, and full aggregate startup validation.

## Installing a Package

Add packages to `options.Packages` in `Bootstrap/AppOptions.cs`:

```csharp
using Kern.Core;
using Kern.Data;
using Kern.Inertia;
using Kern.Jobs;
using Kern.Realtime;

KernOptions options = new()
{
    AppName = "My App",
};

options.Packages.Add(new KernPostgresPackage<AppDbContext>(pg => pg.ConnectionString = databaseUrl));
options.Packages.Add(new KernJobsPackage(jobs => jobs.PostgresConnectionString = databaseUrl));
options.Packages.Add(new KernRealtimePackage(rt => rt.PostgresConnectionString = databaseUrl));
options.Packages.Add(new KernInertiaPackage(inertia => inertia.DefaultTitle = "My App"));
options.Packages.Add(new InspirePackage(cfg => cfg.Quotes.Add("Ship it.")));
```

### Deterministic Precedence

1. Packages in `options.Packages` run in the order listed.
2. Transitive sub-packages added via `app.Packages(...)` run immediately after their parent and are **deduplicated by runtime `Type`**. If the application already listed that package type in `options.Packages`, the top-level instance wins so the application controls its configuration.
3. `options.Register` runs after all packages with application precedence (can replace package commands or asset namespaces).
4. `options.ConfigureBuilder`, `options.ConfigureServices`, `options.ConfigureMiddleware`, `options.Routes.*`, and `options.Commands` run **last**, so the application always has the final word.

## Creating a Package

Implement `IKernPackage`:

```csharp
using Kern.Core;
using Kern.Jobs;
using Kern.Realtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

public sealed class InspirePackage : IKernPackage
{
    public void Register(KernPackageRegistrar app)
    {
        string quote = app.Configuration["INSPIRE_QUOTE"] ?? "Explicit wiring beats hidden magic.";

        app.ConfigureServices(services => services.AddSingleton(new InspireQuoteProvider([quote])));
        app.Web(routes => routes.MapGet("/inspire", (InspireQuoteProvider p) => Results.Text(p.Pick())));
        app.Api(routes => routes.MapGet("/inspire", (InspireQuoteProvider p) => Results.Ok(new { quote = p.Pick() })));
        app.Commands(new InspireQuoteCommand(new InspireQuoteProvider([quote])));

        // Contribute to Kern subsystems without coupling Kern.Core to them:
        app.Jobs(jobs => jobs.RegisterJob<LogQuoteJob, LogQuoteJobHandler>(name: "inspire.log-quote"));
        app.Realtime(rt => rt.AddPublicChannel("inspire"));
    }
}
```

### Idempotency & Zero Global State

Kern may call `Register(KernPackageRegistrar app)` more than once on the same instance (for example, when `KernApp.GetAllCommands` inspects CLI commands before building the web host). Never mutate static fields or append to instance collections across calls — derive fresh state per `Register` call.

## Registrar Capabilities

| Member | Purpose |
| --- | --- |
| `app.Configuration` | Read configuration and environment variables (`IConfiguration`) |
| `app.Environment` | Inspect host environment (`IHostEnvironment?`) when building the host |
| `app.Packages(...)` | Bundle transitive sub-packages (deduplicated by `Type`) |
| `app.Builder<T>()` | Get-or-create a typed mutable builder shared across packages and auto-registered as a singleton if not explicitly bound |
| `app.ConfigureBuilder(...)` | Hook into `WebApplicationBuilder` (logging, configuration, Kestrel) |
| `app.ConfigureServices(...)` | Register DI services, options, health checks, or driver overrides |
| `app.ConfigureMiddleware(...)` | Register ASP.NET Core middleware or map hubs |
| `app.Web(...)` / `app.Api(...)` / `app.Bare(...)` | Register web, `/api`-prefixed, or unprefixed (webhook) endpoints |
| `app.Commands(...)` | Register console commands (app commands with the same name override package commands) |
| `app.Assets(namespace, fileProvider)` | Serve static/embedded files at `/vendor/<namespace>/` with `wwwroot/vendor/<namespace>/` app overrides |
| `app.OnAfterRegister(validate)` | Run post-registration cross-package or option validation after all packages have registered |
| `app.AddProblem(message)` | Report a startup validation error attributed to the package |

## Cross-Package Extensibility (`Builder<T>`)

Packages that want other packages to extend them use `app.Builder<T>()` paired with a C# extension method on `KernPackageRegistrar`:

```csharp
public sealed class BillingHooksBuilder
{
    public List<string> WebhookTopics { get; } = [];
}

public static class BillingRegistrarExtensions
{
    public static KernPackageRegistrar AddBillingWebhook(this KernPackageRegistrar app, string topic)
    {
        app.Builder<BillingHooksBuilder>().WebhookTopics.Add(topic);
        return app;
    }
}
```

Kern's own subsystems (`Kern.Jobs`, `Kern.Realtime`, `Kern.Inertia`) use this exact pattern (`app.Jobs(...)`, `app.Realtime(...)`, `app.ShareInertiaProps(...)`), so third-party packages can contribute jobs, channels, and shared props regardless of registration order.

## Views & Vendor Assets

- **Blazor SSR Views:** Ship components in a standard Razor Class Library (`Microsoft.NET.Sdk.Razor`). Handlers return `new RazorComponentResult<MyPackageComponent>(...)` directly, and ASP.NET Core's `MapStaticAssets()` serves fingerprinted RCL assets under `_content/{PackageId}/...`.
- **Vendor Assets:** For non-RCL packages or overridable static files, call `app.Assets("inspire", new EmbeddedFileProvider(...))`. Files are served at `/vendor/inspire/...`, and any file placed in the application's `wwwroot/vendor/inspire/...` overrides the package file automatically.

## Startup Validation

All package validation errors (invalid settings via `app.AddProblem`, null packages, duplicate command names across packages, built-in command collisions, invalid or colliding asset namespaces) are collected alongside core `KernOptions` errors and thrown together in a single `KernStartupException` before Kestrel binds.

## Testing Packages

Packages do not need their own `Bootstrap/AppOptions.cs`. Test a package by booting a minimal `KernOptions` with `UseTestServer()` (including any subsystem packages your package contributes to):

```csharp
KernOptions options = new()
{
    EnableStaticAssets = false,
    ConfigureBuilder = static builder => builder.WebHost.UseTestServer(),
};
options.Packages.Add(new KernJobsPackage());
options.Packages.Add(new KernRealtimePackage());
options.Packages.Add(new KernInertiaPackage(static inertia => inertia.UseVite = false));
options.Packages.Add(new InspirePackage());

await using WebApplication app = KernApp.Build([], options);
await app.StartAsync(cancellationToken);
using HttpClient client = app.GetTestClient();
```

## First-Party Core Packages

Kern ships 17 packable `Kern.*` core framework packages:

| Package | Role / Entry Point | Guide |
| --- | --- | --- |
| `Kern.Core` | Application host (`KernApp`, `KernOptions`, `IKernPackage`, `KernDiagnostics`) and shared UI primitives (`KernUiPackage`) | [Routing & Blazor SSR](routing-and-ssr.md), [Shared UI Conventions](ui-conventions.md) |
| `Kern.Data` | PostgreSQL EF Core data layer (`KernPostgresPackage<TContext>`) | [PostgreSQL Data Layer](data.md) |
| `Kern.Generators` | Roslyn `IIncrementalGenerator` emitting strict TypeScript `.d.ts` props from `[KernProps]` | [TypeScript Props Generator](generators.md) |
| `Kern.Inertia` | Inertia v3 protocol and Vite integration (`KernInertiaPackage`) | [Inertia v3 & Vite](inertia.md) |
| `Kern.Jobs` | Durable queues, cron scheduler, workflows, and `KernTick` (`KernJobsPackage`) | [Queues](queues.md), [Workflows](workflows.md) |
| `Kern.Mail` | Transactional email over `Kern.Jobs`, Blazor SSR, SMTP, and HTTP API (`KernMailPackage`) | [Transactional Email](mail.md) |
| `Kern.Realtime` | Multi-node SignalR broadcasting and Inertia `.Live()` bridge (`KernRealtimePackage`) | [Realtime & Broadcasting](realtime.md) |
| `Kern.AI` | AI agents, MCP tools, session store, and durable approvals (`KernAIPackage`) | [AI Agents](ai.md) |
| `Kern.Auth` | Cookie sessions, OAuth/OIDC, API tokens, and Data Protection (`KernAuthPackage`) | [Authentication & Sessions](auth.md) |
| `Kern.Observability` | OpenTelemetry SDK, OTLP export, and Rule 14 redaction (`KernObservabilityPackage`) | [Observability](observability.md) |
| `Kern.Cache` | `HybridCache` L1 + distributed L2 cache (`KernCachePackage`) | [Caching](cache.md) |
| `Kern.RateLimiting` | Distributed ASP.NET Core `RateLimiter` (`KernRateLimitingPackage`) | [Rate Limiting](rate-limiting.md) |
| `Kern.Storage` | Object/file storage with S3, local, and in-memory drivers (`KernStoragePackage`) | [Object & File Storage](storage.md) |
| `Kern.Redis` | Optional `StackExchange.Redis` backplane drivers (`KernRedisPackage`) | [Redis Backplane Drivers](redis.md) |
| `Kern.Testing` | Integration testing harness, isolated Postgres, fake assertions, and Inertia helpers (`KernTestApp<TEntryPoint>`) | [Testing Helpers](testing.md) |
| `Kern.Verify` | Verification framework, auth matrix, specs, and Playwright checks (`KernVerifyPackage`) | [Verification Framework](verification.md) |
| `Kern.Cli` | The `kern` global `dotnet tool` (`new`, `make:*`, `dev`, `info`, `verify`) | [CLI Reference](cli.md) |

## Official Contrib Packages (`antosubash/kern-contrib`)

Feature-specific and domain-specific packages that ship their own opinionated UIs, routes, CSS, or vertical domain tables live in [`antosubash/kern-contrib`](https://github.com/antosubash/kern-contrib) as independent `Kern.Contrib.*` NuGet packages built strictly on `Kern.*` public APIs:

| Package | Role / Entry Point | Guide |
| --- | --- | --- |
| `Kern.Contrib.Admin` | Fail-closed zero-JS Blazor SSR operational dashboard and control plane (`KernAdminPackage`) | [kern-contrib/docs/admin.md](https://github.com/antosubash/kern-contrib/blob/main/docs/admin.md) |
