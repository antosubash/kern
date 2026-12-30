# Verification Framework (`Kern.Verify` & `kern verify`)

`Kern.Verify` provides a deterministic, evidence-bearing verification framework so both humans and coding agents can run a single command to verify framework wiring, endpoint authentication & role matrices, backend features, declarative specs, and responsive browser UIs.

## Wiring in `Bootstrap/AppOptions.cs`

Install `KernVerifyPackage` in `Bootstrap/AppOptions.cs`:

```csharp
using Kern.Verify;

options.Packages.Add(new KernVerifyPackage(verify =>
{
    verify.AddVerifier(new TasksFeatureVerifier());
    verify.AddSpecDirectory(Path.Combine(AppContext.BaseDirectory, "Verify"));

    verify.ConfigureAuthMatrix(matrix =>
    {
        matrix.RequireCompleteCoverage = true;

        matrix.AddPersona("member", p => { p.UserId = "verify-member"; p.Roles.Add("Member"); });
        matrix.AddPersona("admin", p => { p.UserId = "verify-admin"; p.Roles.Add("Admin"); });

        matrix.AllowAnonymous("GET", "/api/ping", expectedStatus: 200);
        matrix.RequireAuthenticated("GET", "/api/me", expectedStatus: 200);
        matrix.RequireRoles("GET", "/api/admin/audit", ["Admin"], expectedStatus: 200);
    });
}));
```

## Built-in Framework Verifiers

When `EnableFrameworkChecks` is `true` (default), `KernVerifyPackage` automatically runs:

- `framework:health` — runs `HealthCheckService` and `GET {HealthPath}` (`200 OK`).
- `framework:routes` — inspects `EndpointDataSource` for method/pattern collisions and authorization metadata counts.
- `framework:auth` — verifies `IAuthenticationSchemeProvider` and `IAuthorizationService` wiring when auth is installed.
- `framework:inertia` — verifies Inertia v3 `X-Inertia`, `Vary: X-Inertia`, and JSON page contract (`component`, `props`, `url`, `version`).
- `framework:auth-matrix` — fail-closed **Endpoint Authentication & Role Access Matrix** verification.

## Endpoint Auth & Role Access Matrix (`framework:auth-matrix`)

- **Fail-closed coverage (`RequireCompleteCoverage = true`):** Every non-ignored route in `EndpointDataSource` must be declared in `AuthMatrix.Rules`. Any newly added route missing from the matrix fails verification immediately.
- **Metadata consistency:** Verifies ASP.NET Core `IAuthorizeData` / `IAllowAnonymous` metadata matches each rule and that every declared endpoint is actually registered.
- **Runtime Persona × Endpoint matrix:** Mints real isolated session cookies via ASP.NET Core's `IAuthenticationService.SignInAsync` (exercising `Kern.Auth` and Data Protection with zero hardcoded production secrets) or a custom `AuthenticateRequestAsync` hook, and asserts:
  - **Anonymous on protected routes:** API → `401`, Inertia (`X-Inertia: true`) → `409` + `X-Inertia-Location`, Web HTML → `302` to `LoginPath`.
  - **Forbidden role/persona:** API/Inertia → `403`, Web HTML → `403` or `302`.
  - **Allowed role/persona:** Matches `expectedStatus` or `2xx`/`3xx` (catching `404`/`500` unimplemented or broken endpoints).

## Declarative JSON Specs (`*.verify.json`)

Specs are deserialized with `JsonUnmappedMemberHandling.Disallow` so typos and unknown fields fail loudly at startup. Supported step types: `http`, `inertia`, `cli`, and `browser`.

```json
{
  "feature": "tasks",
  "name": "tasks:declarative-spec",
  "description": "Verifies tasks API, Inertia home component, and route:list CLI",
  "steps": [
    { "type": "http", "method": "GET", "path": "/api/tasks", "expectStatus": 200 },
    { "type": "inertia", "method": "GET", "path": "/", "expectInertiaComponent": "Home" },
    { "type": "cli", "command": "route:list", "expectExitCode": 0, "expectOutputContains": "/api/tasks" },
    {
      "type": "browser",
      "path": "/ssr",
      "viewports": ["Phone", "Desktop"],
      "colorSchemes": ["Light", "Dark"],
      "expectText": "Kern",
      "expectNoConsoleErrors": true,
      "expectNoHorizontalOverflow": true
    }
  ]
}
```

## Headless Browser (Playwright) UI Verification

- Backed by `Microsoft.Playwright` (`PlaywrightBrowserVerifier`) with an isolated `IBrowserContext` per check and an on-demand `EphemeralLoopbackHost` (`http://127.0.0.1:0`) when no `--url` is provided.
- Checks Phone (`360x800`, touch), Tablet (`768x1024`), and Desktop (`1280x800`) viewports, Light/Dark color schemes, console/page errors, failed network requests (`>= 400`), and horizontal overflow.
- Use `FakeBrowserVerifier` via `KernVerifyOptions.BrowserVerifierFactory` for fast, deterministic unit tests.

## Running Verification

```bash
# Run directly against an app binary (in-process, zero port conflicts)
dotnet run --project samples/Kern.Playground --no-launch-profile -- verify
dotnet run --project samples/Kern.Playground --no-launch-profile -- verify --feature auth --json
dotnet run --project samples/Kern.Playground --no-launch-profile -- verify --no-browser
dotnet run --project samples/Kern.Playground --no-launch-profile -- verify --url http://localhost:5178

# Run unified build + format + frontend + app verification via the kern CLI
kern verify
kern verify --feature tasks --json
kern verify --app-only --no-browser
```

Exit codes: `0` = passed, `1` = one or more checks failed, `2` = invalid arguments or unknown `--feature` filter.
