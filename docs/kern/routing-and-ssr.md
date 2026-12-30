# Routing & Blazor SSR

`Kern.Core` wraps ASP.NET Core Minimal APIs with single-file configuration (`KernOptions`), aggregate startup validation, built-in CLI dispatch, route inspection, and native Blazor SSR defaults.

## `KernOptions` & `KernRouteOptions`

`KernOptions` holds every framework setting for an application instance:

| Property | Type | Default | Description |
| --- | --- | --- | --- |
| `AppName` | `string` | `"Kern"` | Non-empty application name. |
| `HealthPath` | `string?` | `"/up"` | Health check route mapped via `MapHealthChecks`. Set to `null` to disable. |
| `EnableRazorComponents` | `bool` | `true` | Calls `builder.Services.AddRazorComponents()`. |
| `EnableStaticAssets` | `bool` | `true` | Calls `app.MapStaticAssets()`. |
| `Packages` | `IList<IKernPackage>` | `[]` | Compile-time packages whose `Register(KernPackageRegistrar)` hooks contribute services, middleware, routes, commands, and assets. |
| `Register` | `Action<KernPackageRegistrar>?` | `null` | Fluent registration hook executed after `Packages`, allowing app-level registrations and overrides. |
| `ConfigureBuilder` | `Action<WebApplicationBuilder>?` | `null` | Hook invoked before `builder.Build()` for host/logging/config setup. |
| `ConfigureServices` | `Action<IServiceCollection>?` | `null` | Hook invoked after `ConfigureBuilder` for DI registrations. |
| `ConfigureMiddleware` | `Action<WebApplication>?` | `null` | Hook invoked after `MapStaticAssets()` and before health/route mapping. |
| `Routes` | `KernRouteOptions` | `new()` | Web and API route registration callbacks. |
| `Commands` | `IList<IKernCommand>` | `[]` | Custom console commands exposed by the app binary. |
| `TimeProvider` | `TimeProvider?` | `null` | Overrides `TimeProvider.System` when provided (useful in tests). |
| `Console` | `IAnsiConsole?` | `null` | Overrides `AnsiConsole.Console` when executing commands. |

`KernRouteOptions`:

| Property | Type | Default | Description |
| --- | --- | --- | --- |
| `Web` | `Action<IEndpointRouteBuilder>?` | `null` | Registers endpoints directly on the root `WebApplication`. |
| `Api` | `Action<IEndpointRouteBuilder>?` | `null` | Registers endpoints under `app.MapGroup(ApiPrefix)`. |
| `ApiPrefix` | `string` | `"/api"` | Base route prefix for `Api` endpoints. |

## `KernApp.Build` & `KernApp.RunAsync`

`KernApp` provides three static entry points:

- `KernApp.Build(string[] args, KernOptions options)` — validates `options`, configures ASP.NET Core services and middleware, maps endpoints, and returns the built `WebApplication`.
- `KernApp.RunAsync(string[] args, KernOptions options, CancellationToken cancellationToken = default)` — validates `options`, then either starts Kestrel or dispatches a registered `IKernCommand`.
- `KernApp.GetAllCommands(KernOptions options)` — returns built-in commands (`serve`, `list`, `route:list`) merged with `options.Commands`, sorted case-insensitively by `Name`.

### Server vs. Command Dispatch

`KernApp.RunAsync` starts the web server when:

- `args` is empty,
- `args[0]` starts with `"--"`, or
- `args[0]` is `"serve"` (case-insensitive; `"serve"` is stripped before passing the remaining args to `Build`).

Otherwise, `args[0]` is matched case-insensitively against `GetAllCommands(options)`. A matching command receives a freshly built `WebApplication` (built with `[]` args) inside `KernCommandContext`. An unknown command writes a red rounded `Spectre.Console` panel and returns exit code `1`.

### Execution Order in `KernApp.Build`

1. `KernStartupValidator.Validate(options)`
2. `WebApplication.CreateBuilder(args)`
3. Core service registrations:
   - `TimeProvider` singleton (`options.TimeProvider ?? TimeProvider.System`)
   - `builder.Services.AddHealthChecks()`
   - `builder.Services.AddValidation()` + `SometimesValidatableInfoResolver.Install(...)` via `PostConfigure<ValidationOptions>`
   - `builder.Services.ConfigureHttpJsonOptions(...)` with `JsonNamingPolicy.CamelCase`, `JsonUnmappedMemberHandling.Disallow`, and `SometimesJsonConverterFactory.Configure(...)`
   - `builder.Services.AddRazorComponents()` (when `EnableRazorComponents` is `true`)
4. `options.ConfigureBuilder?.Invoke(builder)`
5. `options.ConfigureServices?.Invoke(builder.Services)`
6. `WebApplication app = builder.Build()`
7. `app.MapStaticAssets()` (when `EnableStaticAssets` is `true`)
8. `options.ConfigureMiddleware?.Invoke(app)`
9. `app.MapHealthChecks(options.HealthPath)` (when `HealthPath` is not `null`)
10. `options.Routes.Web?.Invoke(app)`
11. `options.Routes.Api?.Invoke(app.MapGroup(options.Routes.ApiPrefix))` (when `Routes.Api` is not `null`)

## Aggregate Startup Validation

`KernStartupValidator.Validate(KernOptions options)` inspects all configuration rules before throwing so every startup problem is reported at once in a single `KernStartupException`:

- `AppName` must not be null, empty, or whitespace.
- `HealthPath` (when non-null) and `Routes.ApiPrefix` must not be blank, must start with `'/'`, and must not contain whitespace.
- `Commands` entries must not be `null`, must have a non-blank `Name` matching `^[a-z][a-z0-9:_-]*$`, must not collide with built-in names (`serve`, `list`, `route:list`, case-insensitive), and must not be duplicated (case-insensitive).

`KernStartupException.Errors` exposes the collected `IReadOnlyList<string>` list, and `Message` formats them as a bulleted summary.

## Health Checks & Strict Input Validation

Kern delegates directly to ASP.NET Core built-ins rather than wrapping them:

- **Health checks:** `AddHealthChecks()` and `MapHealthChecks(options.HealthPath)` expose `/up` by default.
- **Validation:** `KernApp.Build` calls `AddValidation()` to register ASP.NET Core's validation runtime. Because `ValidationsGenerator` runs per compilation, applications with validated Minimal API DTOs should also call `services.AddValidation()` inside `ConfigureServices` in `Bootstrap/AppOptions.cs` so compile-time metadata is emitted for the app assembly's types.
- **Strict JSON:** `JsonUnmappedMemberHandling.Disallow` rejects unknown JSON properties instead of silently ignoring them, paired with `JsonNamingPolicy.CamelCase`. Unlike DataAnnotations validation errors (which return `ValidationProblemDetails` JSON), unknown JSON properties return HTTP `400 Bad Request` with an empty body.

### Partial `PATCH` Payloads (`Sometimes<T>`)

Use `Kern.Core.Sometimes<T>` on `PATCH` request DTOs to distinguish between an omitted JSON property, an explicit `null`, and a provided value without relaxing `JsonUnmappedMemberHandling.Disallow`:

```csharp
using System.ComponentModel.DataAnnotations;
using Kern.Core;

public sealed class PatchTaskRequest
{
    [Required(ErrorMessage = "Title is required.")]
    [StringLength(120, MinimumLength = 2, ErrorMessage = "Title must be between 2 and 120 characters.")]
    public Sometimes<string> Title { get; set; }

    [StringLength(500, ErrorMessage = "Notes cannot exceed 500 characters.")]
    public Sometimes<string?> Notes { get; set; }

    public Sometimes<bool> Done { get; set; }
}
```

- **Omitted property** → `IsPresent == false`; `SometimesValidatableInfoResolver` skips all validation attributes and nested validation, and `SometimesJsonConverterFactory`'s `TypeInfoResolver` modifier omits the property when serializing.
- **Explicit JSON `null`** → `IsPresent == true, Value == null` for nullable and reference types (so `[Required]` fails with HTTP `400` `ValidationProblemDetails`, while nullable `Sometimes<string?>` clears the field). For non-nullable value types (such as `Sometimes<bool>` or `Sometimes<int>`), explicit `null` throws `JsonException` and returns HTTP `400`.
- **Provided value** → `IsPresent == true, Value == value`; all DataAnnotations attributes and nested object/collection validation run against the unwrapped `Value`.
- **Unknown JSON fields** → Still rejected with HTTP `400` by `JsonUnmappedMemberHandling.Disallow` (including inside nested `Sometimes<T>` objects).
- **Factory helpers** → `Sometimes<T>.None` / `Sometimes.None<T>()`, `Sometimes.Of(value)`, `Sometimes<T>.FromValue(value)`, or implicit conversion from `T`. Use `TryGetValue(out var value)` or `ValueOr(fallback)` to read values safely.

## Route Inspection (`KernRouteInspector`)

`KernRouteInspector.GetRoutes(IEnumerable<EndpointDataSource> endpointDataSources)` returns a sorted `IReadOnlyList<KernRouteDescriptor>`:

```csharp
public sealed record KernRouteDescriptor(
    IReadOnlyList<string> Methods,
    string Pattern,
    string? Name,
    string DisplayName);
```

- Empty route patterns are normalized to `"/"`.
- Endpoints without `HttpMethodMetadata` report `["ANY"]`.
- HTTP methods are uppercased, deduplicated, and sorted ordinally.
- `MapStaticAssets()` endpoints (`StaticAssetsEndpointDataSource`, `StaticAssetDescriptor` metadata, and unnamed `{**path:file}` fallbacks) are filtered out by default. Pass `includeStaticAssets: true` to `KernRouteInspector.GetRoutes(endpointDataSources, includeStaticAssets)` to include them.
- Identical `(Pattern, Methods, Name)` entries (such as content-negotiated static asset variants) are deduplicated.
- Results are ordered by `Pattern`, then by joined `Methods`.

The built-in `route:list` command renders this list in a rounded `Spectre.Console` table with color-coded method badges (`GET`, `POST`, `PUT`/`PATCH`, `DELETE`). Pass `--all` (`route:list --all`) to include static asset routes; unknown flags or extra arguments are rejected with exit code `1`.

## Custom Commands (`IKernCommand`)

Implement `IKernCommand` and add the instance to `KernOptions.Commands`:

```csharp
using Kern.Core;
using Spectre.Console;

public sealed class GreetCommand : IKernCommand
{
    public string Name => "app:greet";

    public string Description => "Print a greeting with the current UTC time";

    public Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        string target = context.Arguments.Count > 0 ? context.Arguments[0] : "world";
        string now = context.TimeProvider.GetUtcNow().ToString("O");
        context.Console.MarkupLine($"Hello [green]{target}[/] at {now}");
        return Task.FromResult(0);
    }
}
```

`KernCommandContext` provides:

- `WebApplication App`
- `IReadOnlyList<string> Arguments`
- `IAnsiConsole Console`
- `IReadOnlyList<IKernCommand> Commands`
- `TimeProvider TimeProvider`
- `KernOptions Options`

Invoke custom commands directly from your app binary or via CLI passthrough:

```bash
dotnet run --project samples/Kern.Playground -- app:greet Kern
kern app:greet Kern
```

## Blazor SSR

Kern does not wrap Blazor SSR rendering in a custom result helper. Handlers return ASP.NET Core's native `RazorComponentResult<TComponent>` directly:

```csharp
using Microsoft.AspNetCore.Http.HttpResults;
using MyApp.Components.Pages;

namespace MyApp.Handlers.Home;

public static class HomeHandler
{
    public static RazorComponentResult<HomePage> Show(TimeProvider timeProvider) =>
        new(new
        {
            AppName = "MyApp",
            ServerTimeUtc = timeProvider.GetUtcNow().ToString("yyyy-MM-dd HH:mm:ss 'UTC'"),
        });
}
```

With `EnableRazorComponents = true` and `EnableStaticAssets = true` (the defaults), Blazor SSR pages render semantic HTML with minimal CSS (such as `wwwroot/css/kern.css` using `color-scheme: light dark` and `prefers-color-scheme`), zero required JavaScript, and no Node.js build step.
