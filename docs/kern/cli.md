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
| `kern new <name>` | Scaffold a new Kern `.NET 11` application (`ssr` or `inertia`). |
| `kern dev` | Run `dotnet watch run` (and `npm run dev` concurrently when `package.json` is present). |
| `kern info` | Display Kern, .NET runtime/SDK, OS, project, frontend, and `psql` diagnostics. |
| `kern verify` | Run build, format, frontend, framework, auth matrix, spec, and browser verification checks. |
| `kern help` / `--help` / `-h` | Show help output (`help` maps to `--help`). |
| `kern --version` / `-v` | Show the CLI informational/assembly version. |

### `kern new`

```bash
kern new <name> [-t|--template <TEMPLATE>] [-o|--output <DIR>] [--force]
```

- `<name>` — required; 1–64 characters, starts with a letter, contains only letters, digits, `.`, `_`, or `-`, and must not contain `..`, `/`, or `\`.
- `-t|--template <TEMPLATE>` — `ssr` or `inertia` (case-insensitive). If omitted, prompts interactively when the console supports interactivity; otherwise defaults to `ssr`.
- `-o|--output <DIR>` — optional target directory (defaults to `./<name>`).
- `--force` — allow scaffolding into a non-empty directory.

Validation collects all errors at once (`ProjectScaffolder.Validate`) and prints them in a red error panel with exit code `1`. Every generated file path is verified to remain inside the target directory. On success, `kern new` prints a `Spectre.Console` file `Tree` and a rounded `Next steps` panel with elapsed time from `TimeProvider`.

Each scaffolded project includes:

- A `<name>.slnx` solution file referencing `<name>.csproj`.
- NuGet `<PackageReference>` entries matching the installed `kern` CLI version (clean SemVer without build metadata): `Kern.Core` and `Kern.Verify` for both templates (with `KernVerifyPackage` registered in `Bootstrap/AppOptions.cs`), plus `Kern.Inertia` and `Kern.Generators` for `inertia`.
- `Program.cs` wired to `KernApp.RunAsync(args, AppOptions.Create())`, `Routes/WebRoutes.cs`, and `Routes/ApiRoutes.cs` (plus `Models/HomeProps.cs`, `KernInertiaPackage` registration, `Resources/views/app.html` with `{{title}}`/`{{head}}`/`{{body}}` placeholders, `@microsoft/signalr`, and `Resources/js/lib/useKernLive.ts` for `inertia`).
- All version-matched `docs/kern/*.md` guides embedded directly into the generated app under `docs/kern/` so developers and coding agents have accurate offline documentation matching the scaffolded packages.

### `kern dev`

```bash
kern dev [--project <PATH>]
```

- `--project <PATH>` — optional explicit path to a `.csproj` file. When omitted, the current directory must contain exactly one `.csproj` file.

`kern dev` starts `dotnet watch run --project <projectPath>` (output prefixed `[server]` in cyan). If `package.json` exists in the project directory, it also starts `npm run dev` (`npm.cmd` on Windows, prefixed `[vite]` in magenta). Standard error lines are prefixed in red. If either process exits, the other is cancelled and terminated (`Kill(entireProcessTree: true)`). `Ctrl+C` cancels cleanly.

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

Any first argument not in the built-in command set (`new`, `dev`, `info`, `verify`, `-h`, `--help`, `-v`, `--version`, `help`) is handled by `PassthroughRunner`:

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
