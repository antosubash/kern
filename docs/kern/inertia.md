# Inertia v3 & Vite

`Kern.Inertia` implements the Inertia v3 server protocol and Vite dev/manifest integration on top of ASP.NET Core Minimal APIs. It has no dependency on `Kern.Core` and can be wired into any `WebApplication`.

## Setup

Register services with `AddKernInertia` and add the middleware with `UseKernInertia`:

```csharp
using Kern.Core;
using Kern.Inertia;

KernOptions options = new()
{
    ConfigureServices = services =>
    {
        services.AddKernInertia(inertia =>
        {
            inertia.DefaultTitle = "MyApp";
            inertia.RootView = "app";
            inertia.EncryptHistory = false;
            inertia.UseVite = true;
            inertia.Vite.EntryPoint = "Resources/js/app.tsx";
            inertia.Share = static (ctx, ct) => Task.FromResult(new InertiaProps
            {
                ["app.name"] = "MyApp",
            });
        });
    },
    ConfigureMiddleware = app =>
    {
        app.UseKernInertia();
    },
    Routes =
    {
        Web = app =>
        {
            app.MapGet("/", () => Inertia.Render("Home", new { message = "Hello from Kern" }));
        },
    },
};
```

> Calling `Inertia.Render(...)` without `app.UseKernInertia()` throws an `InvalidOperationException`.

## `KernInertiaOptions`

| Property | Type | Default | Description |
| --- | --- | --- | --- |
| `RootView` | `string` | `"app"` | Loads `Resources/views/{RootView}.html` relative to `ContentRootPath`. Rejects path separators and `..`. Falls back to the embedded `Templates/app.html`. |
| `RootTemplate` | `string?` | `null` | Inline HTML template overriding `RootView` and the embedded template. Supports `{{title}}`, `{{head}}`, and `{{body}}`. |
| `RootId` | `string` | `"app"` | DOM element ID rendered on `<div id="..." data-page="..."></div>`. |
| `DefaultTitle` | `string` | `"Kern"` | HTML-encoded value injected into `{{title}}`. |
| `EncryptHistory` | `bool` | `false` | Sets `encryptHistory: true` on page payloads. |
| `UseVite` | `bool` | `true` | Renders tags via `KernVite.RenderTags()` when `HeadTags` is `null`. |
| `RealtimeHubPath` | `string` | `"/_kern/realtime"` | SignalR hub path emitted in `props._kernLive.hubUrl` for `.Live(...)` props. Validated in `AddKernInertia`. |
| `Vite` | `KernViteOptions` | `new()` | Vite hot-file and manifest configuration. |
| `Share` | `Func<HttpContext, CancellationToken, Task<InertiaProps>>?` | `null` | Per-request shared props callback invoked by `KernInertiaMiddleware`. |
| `Version` | `Func<HttpContext, string>?` | `null` | Custom asset version resolver. Defaults to `KernVite.GetManifestHash()`. |
| `HeadTags` | `Func<HttpContext, string>?` | `null` | Custom `{{head}}` tag generator overriding `UseVite`. |

## Rendering, Locations & Validation Errors

`Kern.Inertia.Inertia` exposes the main response and prop helpers:

- `Inertia.Render(string component, InertiaProps? props = null)` — renders an Inertia page response using an `InertiaProps` dictionary (ordinal key comparer).
- `Inertia.Render<TProps>(string component, TProps props, JsonTypeInfo<TProps>? typeInfo = null)` — accepts `InertiaProps`, `IDictionary<string, object?>`, or any object that serializes to a JSON object (camelCase property naming, unchanged dictionary keys). Throws `ArgumentException` if serialization does not produce a JSON object.
- `Inertia.Location(string url)` / `Inertia.Location(Uri url)` — returns `409 Conflict` with the `X-Inertia-Location` header for client-side full redirects.
- `Inertia.ValidationErrors(HttpContext context, IDictionary<string, string[]> errors, string? errorBag = null)` — attaches field error arrays under `props["errors"]`, or under `props["errors"][errorBag]` when `errorBag` is supplied. Works whether called before or after `UseKernInertia()` runs.

## Composable `InertiaProp`

Use `Inertia` factory methods to wrap values or async factories in an `InertiaProp`, then chain modifiers fluently:

### Factory Methods

| Helper | Behavior |
| --- | --- |
| `Inertia.Always(value \| factory)` | Always evaluated and included on both full and partial loads (still skipped if marked `Once` and listed in `X-Inertia-Except-Once-Props` without `Fresh()` or explicit request). |
| `Inertia.Optional(factory)` | Excluded on initial (non-partial) loads and not listed in `deferredProps`. Included on partial reloads only when matched by `X-Inertia-Partial-Data` and not excluded by `X-Inertia-Partial-Except`. |
| `Inertia.Lazy(factory)` | Evaluated on initial (non-partial) loads and skipped without invoking the factory on partial reloads that do not request it (use `Optional` when you want a prop omitted from initial loads). |
| `Inertia.Defer(factory, group = "default")` | Excluded on initial loads and listed in `deferredProps[group]`. Included on partial reloads when matched by `X-Inertia-Partial-Data` and not excluded by `X-Inertia-Partial-Except`. |
| `Inertia.Merge(value)` | Shorthand for eager prop with `.Merge()` (`InertiaPropMerge.Append`). |
| `Inertia.DeepMerge(value)` | Shorthand for eager prop with `.DeepMerge()` (`InertiaPropMerge.DeepMerge`). |
| `Inertia.Once(value, key = null, ttl = null)` | Shorthand for eager prop with `.Once(key, ttl)`. |
| `Inertia.Live(channel, value \| factory)` | Shorthand for eager prop with `.Live(channel)` (supports value, sync factory, or async factory). |

Both sync (`Func<object?>`) and async (`Func<HttpContext, CancellationToken, Task<object?>>`) factories are supported on `Optional`, `Lazy`, `Defer`, and `Live`; `Always` supports a value or async factory.

### Fluent Modifiers (`InertiaProp`)

| Method | Effect |
| --- | --- |
| `.Merge()` | Sets `MergeMode = InertiaPropMerge.Append`; recorded in `mergeProps`. |
| `.Prepend()` | Sets `MergeMode = InertiaPropMerge.Prepend`; recorded in `prependProps`. |
| `.DeepMerge()` | Sets `MergeMode = InertiaPropMerge.DeepMerge`; recorded in `deepMergeProps`. |
| `.MatchOn(params string[] keys)` | Records `${path}.${key}` entries in `matchPropsOn`. Requires at least one non-whitespace key. |
| `.Live(params string[] channels)` | Subscribes the prop path to one or more validated `Kern.Realtime` channels; emits metadata-only `props._kernLive` (preserved across deferred and partial reloads). See [Multi-Node Realtime & Broadcasting](realtime.md). |
| `.Once(string? key = null, TimeSpan? ttl = null)` | Marks `IsOnce = true`. Recorded in `onceProps[key ?? path]` as `{ prop: path, expiresAt?: unixMs }` using `TimeProvider`. `ttl`, if supplied, must be positive. |
| `.Fresh()` | Forces a `Once` prop to re-send even when listed in `X-Inertia-Except-Once-Props`. |
| `.Group(string group)` | Sets `DeferredGroup`. Valid only on deferred props (`InvalidOperationException` otherwise). |

### Live Props (`.Live(...)`)

When any prop declares `.Live(...)` channels, `InertiaResult` emits `props._kernLive` with `{ hubUrl, channels }` using `KernInertiaOptions.RealtimeHubPath` (default `"/_kern/realtime"`). It is omitted when no live props exist and preserved across deferred and partial reloads. See [Multi-Node Realtime & Broadcasting](realtime.md) for the full `_kernLive` contract, `useKernLive` hook convention, and playground example.

## Dotted-Key & Shared Prop Merging

Shared props (`KernInertiaOptions.Share`) and page props are resolved with exact-key precedence and dotted-path nesting:

- Every shared entry whose exact key is not present in `pageProps` is included first, followed by all `pageProps` entries.
- When a key contains dots (for example `"auth.user"` from `Share` and `"auth.role"` from the page), `InertiaPropResolver` expands the path into nested dictionaries so `props.auth` contains both `user` and `role`.
- When a dictionary value contains nested `InertiaProp` instances, it is traversed recursively using dot-joined child paths (`parent.child`), allowing partial reloads and metadata (`deferredProps`, `mergeProps`, `onceProps`, etc.) to target individual nested keys.
- If `validationErrors` were recorded for the request, they are placed at `props["errors"]`.

## Protocol Behavior

`KernInertiaMiddleware` and `InertiaResult` implement the following protocol rules:

- **HTML vs. JSON:** When `X-Inertia: true` (case-insensitive) is sent, the response is `200 OK` with `application/json; charset=utf-8` and response header `X-Inertia: true`. Otherwise, the response is `200 OK` with `text/html; charset=utf-8` and HTML-encoded JSON in `data-page`.
- **`Vary: X-Inertia`:** Appended without duplication to both HTML and JSON Inertia responses.
- **Asset version mismatch (`409`):** On `X-Inertia: true` `GET` requests, if both the server version and `X-Inertia-Version` are non-empty and differ, the middleware short-circuits with `409 Conflict` and `X-Inertia-Location` set to the current request URL (`PathBase + Path + QueryString`).
- **Redirect rewrite (`302 -> 303`):** On `X-Inertia: true` requests using `PUT`, `PATCH`, `DELETE`, or `QUERY`, `302 Found` responses are rewritten to `303 See Other`.
- **Partial reloads:** Active when `X-Inertia-Partial-Component` matches the rendered component name (ordinal). CSV headers:
  - `X-Inertia-Partial-Data` — include matching paths or dotted-prefix ancestors.
  - `X-Inertia-Partial-Except` — exclude matching paths or dotted-prefix ancestors.
  - `X-Inertia-Reset` — suppresses `mergeProps`, `prependProps`, `deepMergeProps`, and `matchPropsOn` metadata for matching paths.
  - `X-Inertia-Except-Once-Props` — skips `Once` props matching `OnceKey ?? path` unless `.Fresh()` is set or the path is explicitly requested via `X-Inertia-Partial-Data`.

Page payloads always contain `component`, `props`, `url`, and `version`. Optional keys emitted only when present/enabled are `encryptHistory`, `clearHistory`, `deferredProps`, `mergeProps`, `prependProps`, `deepMergeProps`, `matchPropsOn`, and `onceProps`.

## Vite Integration (`KernVite` & `KernViteOptions`)

`KernVite` switches automatically between the Vite dev server (when the hot file exists) and built manifest assets.

| `KernViteOptions` Property | Default | Description |
| --- | --- | --- |
| `BuildDirectory` | `"build"` | Subdirectory under `wwwroot` containing built assets. |
| `ManifestPath` | `".vite/manifest.json"` | Manifest path relative to `BuildDirectory`. |
| `HotFilePath` | `"hot"` | Hot file path relative to `wwwroot`. |
| `EntryPoint` | `"Resources/js/app.tsx"` | Default entry passed to `RenderTags()`. |
| `UseReactRefresh` | `true` | Emits the `@react-refresh` preamble in hot mode. |
| `BasePath` | `null` | Asset URL prefix. Defaults to `/{BuildDirectory.Trim('/')}/`. |

Key `KernVite` methods:

- `IsRunningHot()` — returns `true` when `{WebRoot}/{HotFilePath}` exists.
- `HasManifest()` — returns `true` when `{WebRoot}/{BuildDirectory}/{ManifestPath}` exists.
- `RenderTags(params string[] entryPoints)` — defaults to `EntryPoint`. In hot mode, validates an `http://` or `https://` URL and emits optional React Refresh preamble, `@vite/client`, and entry scripts. In build mode, loads and caches the manifest (keyed on file write time and length), recursively collects CSS from `imports`, and emits `<link rel="stylesheet">` tags before `<script type="module">` tags. Throws `InvalidOperationException` if neither hot file nor manifest exists, the hot URL is invalid, or an entry is missing/malformed.
- `GetManifestHash()` — returns `string.Empty` while running hot or if no manifest exists; otherwise returns a cached lowercase SHA-256 hex digest of the manifest bytes.
