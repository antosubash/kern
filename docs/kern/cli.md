# CLI Reference

`Kern.Cli` is packaged as the `kern` global `dotnet tool` (`PackAsTool=true`, `ToolCommandName=kern`). It uses `Spectre.Console` and `Spectre.Console.Cli` with strict parsing and zero global state.

Install globally from NuGet.org:

```bash
dotnet tool install --global Kern.Cli
```

From inside this repository you can also invoke it without installing globally:

```bash
dotnet run --project src/Kern.Cli -- <command> [options]
```

## Built-In Commands

| Command | Description |
| --- | --- |
| `kern new <name>` | Scaffold a new Kern `.NET 11` application (`ssr` or `inertia`) with optional feature presets. |
| `kern make:handler <name>` | Generate a resource handler (`Handlers/<Name>/<Name>Handler.cs`) and verification check/stub. |
| `kern make:job <name>` | Generate a typed `IKernJob` record and `IKernJobHandler<TJob>`. |
| `kern make:workflow <name>` | Generate a typed `IKernWorkflow` record and `IKernWorkflowHandler<TWorkflow>`. |
| `kern make:package <name>` | Generate an `IKernPackage`, options class, and startup validator. |
| `kern dev` | Run `dotnet watch run` (and `npm run dev` concurrently when `package.json` is present). |
| `kern info` | Display Kern, .NET runtime/SDK, OS, project, frontend, and `psql` diagnostics. |
| `kern verify` | Run build, format, frontend, framework, auth matrix, spec, and browser verification checks. |
| `kern help` / `--help` / `-h` | Show help output (`help` maps to `--help`). |
| `kern --version` / `-v` | Show the CLI informational/assembly version. |

### `kern new`

```bash
kern new <name> [-t|--template <TEMPLATE>] [-o|--output <DIR>] [--force] \
  [--with-postgres] [--with-auth] [--with-jobs] [--with-realtime] [--with-ai] \
  [--with-redis] [--with-storage] [--with-mail] [--with-admin] [--preset minimal|full]
```

- `<name>` — required; 1–64 characters, starts with a letter, contains only letters, digits, `.`, `_`, or `-`, and must not contain `..`, `/`, or `\`.
- `-t|--template <TEMPLATE>` — `ssr` or `inertia` (case-insensitive). If omitted, prompts interactively when the console supports interactivity; otherwise defaults to `ssr`.
- `-o|--output <DIR>` — optional target directory (defaults to `./<name>`).
- `--force` — allow scaffolding into a non-empty directory.
- `--with-postgres` — adds `Kern.Data`, generates `Data/AppDbContext.cs`, and registers `KernPostgresPackage<AppDbContext>` when `DATABASE_URL` is set.
- `--with-jobs` — adds `Kern.Jobs`, generates `Jobs/WelcomeJob.cs`, and registers `KernJobsPackage` (PostgreSQL when `DATABASE_URL` is set; in-memory fallback otherwise).
- `--with-auth` — adds `Kern.Auth`, generates `Handlers/Auth/AuthHandler.cs`, maps `GET /api/auth/me` with `.RequireAuthorization()`, and registers `KernAuthPackage`.
- `--with-realtime` — adds `Kern.Realtime` and registers public (`updates`) and fail-closed authenticated (`users:{userId}`) channels.
- `--with-ai` — adds `Kern.AI`, generates a zero-key `Services/StarterChatClient.cs`, and registers `KernAIPackage`.
- `--with-redis` — adds `Kern.Redis` and registers `KernRedisPackage` when `REDIS_URL` is set.
- `--with-storage` — adds `Kern.Storage` with a safe in-memory development driver and `STORAGE_SIGNING_SECRET` wiring.
- `--with-mail` — adds `Kern.Mail` with queued dispatch and a default sender address.
- `--with-admin` — adds `Kern.Admin` with an explicit fail-closed `KernAdmin` authorization policy.
- `--preset <minimal|full>` — `full` enables all `--with-*` batteries at once; unknown presets fail loudly.

When one or more presets are enabled, `Bootstrap/AppOptions.cs` wires packages in safe order (`Data -> Jobs -> Mail -> Auth -> Realtime -> AI -> Storage -> Redis -> Admin -> Inertia`) and calls `services.AddValidation()` inside `ConfigureServices`. Apps fall back to zero-config in-memory stores whenever `DATABASE_URL` is unset.

Validation collects all errors at once (`ProjectScaffolder.Validate`) and prints them in a red error panel with exit code `1`. Every generated file path is verified to remain inside the target directory. On success, `kern new` prints a `Spectre.Console` file `Tree` and a rounded `Next steps` panel with elapsed time from `TimeProvider`.

Each scaffolded project includes:

- A `<name>.slnx` solution file referencing `<name>.csproj`.
- NuGet `<PackageReference>` entries matching the installed `kern` CLI version (clean SemVer without build metadata): `Kern.Core` and `Kern.Verify` for both templates (with `KernVerifyPackage` registered in `Bootstrap/AppOptions.cs`), `Kern.Inertia` and `Kern.Generators` for `inertia`, plus any selected preset packages.
- `Program.cs` wired to `KernApp.RunAsync(args, AppOptions.Create())`, `Routes/WebRoutes.cs`, and `Routes/ApiRoutes.cs` (plus `Models/HomeProps.cs`, `KernInertiaPackage` registration, `Resources/views/app.html` with `{{title}}`/`{{head}}`/`{{body}}` placeholders, `@microsoft/signalr`, and `Resources/js/lib/useKernLive.ts` for `inertia`).
- All version-matched `docs/kern/*.md` guides embedded directly into the generated app under `docs/kern/` so developers and coding agents have accurate offline documentation matching the scaffolded packages.

### `kern make:*`

```bash
kern make:handler <name> [-o|--output <DIR>] [-p|--project <PATH>] [--force]
kern make:job <name> [-o|--output <DIR>] [-p|--project <PATH>] [--force]
kern make:workflow <name> [-o|--output <DIR>] [-p|--project <PATH>] [--force]
kern make:package <name> [-o|--output <DIR>] [-p|--project <PATH>] [--force]
kern make:seeder <name> [-o|--output <DIR>] [-p|--project <PATH>] [--force]
kern make:event <name> [-o|--output <DIR>] [-p|--project <PATH>] [--force]
kern make:listener <name> [-o|--output <DIR>] [-p|--project <PATH>] [--force]
kern make:factory <name> [-o|--output <DIR>] [-p|--project <PATH>] [--force]
kern make:policy <name> [-o|--output <DIR>] [-p|--project <PATH>] [--force]
kern make:notification <name> [-o|--output <DIR>] [-p|--project <PATH>] [--force]
kern make:job-middleware <name> [-o|--output <DIR>] [-p|--project <PATH>] [--force]
```

- `<name>` — required; 1–64 characters, valid ASCII C# identifier starting with a letter, no path separators or traversal segments (`..`, `/`, `\`), and not a C# reserved or contextual keyword.
- `-o|--output <DIR>` — optional output directory (defaults to the discovered project directory).
- `-p|--project <PATH>` — optional explicit `.csproj` path used to resolve `<RootNamespace>` and installed packages (for example, detecting `Kern.Verify`).
- `--force` — overwrite existing generated files. Without `--force`, all target paths are validated before any file is written.

Generated files and registration snippets:

- `make:handler <Name>` — creates `Handlers/<Name>/<Name>Handler.cs` and `Verify/<Name>Verifier.cs` (implements `IKernVerifier` when `Kern.Verify` is referenced, or a zero-dependency `HttpClient` check stub otherwise) and prints route registration lines.
- `make:job <Name>` — creates `Jobs/<Name>Job.cs` containing `<Name>Job : IKernJob` and `<Name>JobHandler : IKernJobHandler<<Name>Job>`.
- `make:workflow <Name>` — creates `Workflows/<Name>Workflow.cs` containing `<Name>Workflow : IKernWorkflow` and `<Name>WorkflowHandler : IKernWorkflowHandler<<Name>Workflow>`.
- `make:package <Name>` — creates `Packages/<Name>Options.cs`, `Packages/<Name>Validator.cs`, and `Packages/<Name>Package.cs` wired through `OnAfterRegister` and `registrar.AddProblem(...)`.
- `make:seeder <Name>` — creates `Data/Seeders/<Name>Seeder.cs` implementing `IKernSeeder`.
- `make:event <Name>` / `make:listener <Name>` — creates typed `IKernEvent` and `IKernEventListener<TEvent>` files under `Events/` and `Listeners/`.
- `make:factory <Name>` — creates an immutable `KernFactory<T>` under `Tests/Factories/<Name>Factory.cs`.
- `make:policy <Name>` — creates a fail-closed resource `AuthorizationHandler` under `Authorization/<Name>AuthorizationHandler.cs`.
- `make:notification <Name>` — creates a multi-channel `INotification` under `Notifications/<Name>Notification.cs`.
- `make:job-middleware <Name>` — creates a scoped `IKernJobMiddleware` under `Jobs/Middleware/<Name>JobMiddleware.cs`.

### `kern dev`

```bash
kern dev [--project <PATH>] [--no-types]
```

- `--project <PATH>` — optional explicit path to a `.csproj` file. When omitted, the current directory must contain exactly one `.csproj` file.
- `--no-types` — disable automatic `types:generate` synchronization on startup and C# file changes.

`kern dev` starts `dotnet watch run --project <projectPath>` (output prefixed `[server]` in cyan). If `package.json` exists in the project directory, it also starts `npm run dev` (`npm.cmd` on Windows, prefixed `[vite]` in magenta), and when a `types:generate` command is present under `Commands/` (unless `--no-types` is passed), automatically runs `types:generate` on startup and on debounced `.cs` file changes (prefixed `[types]` in yellow). Standard error lines are prefixed in red. If either process exits, the other is cancelled and terminated (`Kill(entireProcessTree: true)`). `Ctrl+C` cancels cleanly.

### `kern info`

```bash
kern info
```

Prints a diagnostic table containing:

- `Kern Version`, `.NET Runtime`, `.NET SDK`, `OS & Architecture`
- `Working Directory` and `Detected Project`
- `Rendering Mode` (`Hybrid (Blazor SSR + Inertia v3)`, `Inertia v3`, `Blazor SSR`, or `Unknown`)
- `Frontend` (`package.json + Vite`, `package.json`, or `None (zero Node.js)`)
- `PostgreSQL CLI` (checks whether `psql` is available on `PATH`)
- `Timestamp` (UTC from `TimeProvider`)

### `kern verify`

```bash
kern verify [--feature <NAME>] [--category <NAME>] [--app-only] [--no-browser] [--json] [--list]
```

Runs solution build, formatting, frontend checks (when `package.json` is present), built-in framework verifiers, the fail-closed endpoint auth & role matrix, declarative `*.verify.json` specs, and headless Playwright UI checks. If the target app does not yet have `Kern.Verify` installed, `kern verify` automatically installs `Kern.Verify`, registers `KernVerifyPackage` in `Bootstrap/AppOptions.cs`, rebuilds, and runs verification. Use `--static-only` to run only build/format/frontend checks, `--app-only` to skip outer build/frontend steps, `--no-browser` to skip Playwright UI checks, `--list` to enumerate registered verifiers, and `--json` for machine-readable output. See [Verification Framework](verification.md) for full details.

## App Command Passthrough

Any first argument not in the built-in command set (`new`, `dev`, `info`, `verify`, `make:handler`, `make:job`, `make:workflow`, `make:package`, `-h`, `--help`, `-v`, `--version`, `help`) is handled by `PassthroughRunner`:

```bash
kern list
kern route:list
kern <custom-command> [args...]
```

When a single `.csproj` is found in the current directory, `PassthroughRunner` runs:

```bash
dotnet run --project <csproj> -- <args...>
```

Output lines from stdout and stderr are forwarded to `IAnsiConsole`, and the child process exit code is returned (`130` if cancelled).

## Strict Parsing & Refusal Behavior

- `Spectre.Console.Cli` strict parsing is enabled (`config.Settings.StrictParsing = true; config.UseStrictParsing();`), so unknown flags or invalid arguments on built-in commands fail immediately.
- Unknown top-level flags (any unrecognized first argument starting with `-`, such as `kern --bogus`) are refused by `PassthroughRunner` with a red `Unknown option` panel and exit code `1` instead of being forwarded to `dotnet run`.
- Missing, non-`.csproj`, or ambiguous (multiple `.csproj` files in the current directory) project discovery fails explicitly with an actionable error panel.

## Testable `Spectre.Console` Design

`KernCliApp.RunAsync(string[] args, IAnsiConsole console, TimeProvider timeProvider, CancellationToken cancellationToken = default)` avoids global state by creating a fresh instance-scoped `KernTypeRegistrar` (`ITypeRegistrar`) per invocation and registering the supplied `IAnsiConsole` and `TimeProvider`. Tests inject `TestConsole` (`Spectre.Console.Testing`) and `FakeTimeProvider` (`Microsoft.Extensions.TimeProvider.Testing`) to run commands deterministically without touching global console or clock state.
