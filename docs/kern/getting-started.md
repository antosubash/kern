# Getting Started

This guide covers installing prerequisites, scaffolding a new Kern application, understanding the generated layout, and running your app locally.

## Prerequisites

- **.NET 11 SDK** (`global.json` pins `11.0.101` with `rollForward: "latestFeature"`).
- **Node.js 22+** (only required for the `inertia` template; `ssr` requires zero Node.js).
- **PostgreSQL** (optional for starter apps; planned as the single database for data features).

Verify your SDK:

```bash
dotnet --version
```

## Installing the `kern` CLI

Install `Kern.Cli` as a global `.NET` tool from NuGet.org:

```bash
dotnet tool install --global Kern.Cli
```

To update an existing installation:

```bash
dotnet tool update --global Kern.Cli
```

## Scaffolding a Project

Run the `kern` CLI (or invoke it from this repository with `dotnet run --project src/Kern.Cli -- ...`):

```bash
# Blazor SSR (minimal CSS, zero JS, zero Node.js)
kern new my-app --template ssr

# Inertia v3 + React 19 + TypeScript 7 + Vite 8 + Tailwind 4 + Biome 2
kern new my-app --template inertia
```

Options for `kern new`:

- `-t|--template <TEMPLATE>` — `ssr` or `inertia`. When omitted in an interactive terminal, Kern displays a selection prompt; in non-interactive shells, it defaults to `ssr`.
- `-o|--output <DIR>` — target directory (defaults to `./<name>`).
- `--force` — allow writing into a non-empty directory.

Every scaffolded app includes a `.slnx` solution file, `Properties/launchSettings.json` configured for `Development`, package references matching the `kern` CLI version (`Kern.Core` and `Kern.Verify`, plus `Kern.Inertia` and `Kern.Generators` for Inertia) with `KernVerifyPackage` registered by default, and all version-matched `docs/kern/*.md` guides copied into the project.

## Directory Structure

### Blazor SSR template (`--template ssr`)

```text
my-app/
├── my-app.slnx
├── my-app.csproj
├── Properties/launchSettings.json
├── Program.cs
├── Bootstrap/AppOptions.cs
├── Routes/
│   ├── WebRoutes.cs
│   └── ApiRoutes.cs
├── Handlers/Home/HomeHandler.cs
├── Components/_Imports.razor
├── Components/Pages/HomePage.razor
├── wwwroot/css/kern.css
├── AGENTS.md
├── CLAUDE.md
└── docs/kern/
    ├── getting-started.md
    ├── cli.md
    ├── packages.md
    ├── auth.md
    ├── ai.md
    ├── observability.md
    ├── cache.md
    ├── rate-limiting.md
    └── ... (all version-matched Kern guides)
```

### Inertia v3 template (`--template inertia`)

```text
my-app/
├── my-app.slnx
├── my-app.csproj
├── Properties/launchSettings.json
├── Program.cs
├── Bootstrap/AppOptions.cs
├── Routes/
│   ├── WebRoutes.cs
│   └── ApiRoutes.cs
├── Models/HomeProps.cs
├── Handlers/Home/HomeHandler.cs
├── Resources/
│   ├── views/app.html
│   ├── css/app.css
│   └── js/
│       ├── app.tsx
│       └── pages/Home.tsx
├── package.json
├── vite.config.ts
├── tsconfig.json
├── biome.json
├── AGENTS.md
├── CLAUDE.md
└── docs/kern/
    ├── getting-started.md
    ├── cli.md
    ├── packages.md
    ├── auth.md
    ├── ai.md
    ├── observability.md
    ├── cache.md
    ├── rate-limiting.md
    └── ... (all version-matched Kern guides)
```

## Single-File Wiring (`Bootstrap/AppOptions.cs`)

Scaffolded apps boot directly through `KernApp.RunAsync` in `Program.cs`:

```csharp
using Kern.Core;
using MyApp.Bootstrap;

return await KernApp.RunAsync(args, AppOptions.Create());
```

All services, packages (`IKernPackage`), routes, and custom commands are configured in `Bootstrap/AppOptions.cs`. Both templates register `Routes.Web = WebRoutes.Map` and `Routes.Api = ApiRoutes.Map`. Inertia apps register `KernInertiaPackage` via `options.Packages.Add(...)`:

```csharp
using Kern.Core;
using Kern.Inertia;
using MyApp.Routes;

namespace MyApp.Bootstrap;

public static class AppOptions
{
    public static KernOptions Create()
    {
        KernOptions options = new()
        {
            AppName = "MyApp",
            HealthPath = "/up",
            ConfigureServices = services =>
            {
                // Register application services here.
            },
        };

        options.Packages.Add(new KernInertiaPackage(static inertia =>
        {
            inertia.DefaultTitle = "MyApp";
            inertia.UseVite = true;
            inertia.Vite.EntryPoint = "Resources/js/app.tsx";
        }));

        options.Routes.Web = WebRoutes.Map;
        options.Routes.Api = ApiRoutes.Map;

        return options;
    }
}
```

SSR apps follow the same `AppOptions.Create()` structure without `KernInertiaPackage`, enabling Razor components and static assets directly on `KernOptions`. Additional Kern subsystems (such as PostgreSQL, Auth, Cache, Jobs, Rate Limiting, Realtime, Observability, and AI) and custom libraries implement `IKernPackage` and are registered the same way via `options.Packages.Add(...)`. See `docs/kern/packages.md` for details.

## Inertia Props and Root Shell

In the `inertia` template:

- **`Models/HomeProps.cs`** defines page prop records decorated with `[KernProps]`. `Kern.Generators` emits strict compile-time TypeScript `.d.ts` definitions for your React pages from these records.
- **`Resources/views/app.html`** provides the root HTML document using the `{{title}}`, `{{head}}`, and `{{body}}` placeholders populated by `KernInertiaPackage` with the page title, Vite dev/manifest tags, and serialized Inertia payload.

## Bundled Version-Matched Docs

`kern new` embeds all `docs/kern/*.md` guides from the matching CLI version directly into every scaffolded project (including `getting-started.md`, `cli.md`, `packages.md`, `auth.md`, `ai.md`, `observability.md`, `cache.md`, `rate-limiting.md`, and the rest of the framework reference guides). Because the docs live alongside your app code, both developers and coding agents guided by `AGENTS.md` and `CLAUDE.md` always have accurate, offline, version-matched documentation.

## Running Locally

From inside your project directory:

```bash
# Inertia apps only: install frontend packages first
npm install

# Start the development server
kern dev
```

`kern dev` locates the `.csproj` (or accepts `--project <PATH>`) and runs:

- `dotnet watch run --project <csproj>` (output prefixed `[server]`).
- `npm run dev` (output prefixed `[vite]`) whenever `package.json` is present in the project directory.

Press `Ctrl+C` to stop all child processes. For SSR apps without `package.json`, you can also run `dotnet watch run` directly.

## Verification Commands

### In the Kern repository

```bash
dotnet restore
dotnet build --no-restore -warnaserror
dotnet format --verify-no-changes
dotnet test --no-build
```

Run the frontend checks inside `samples/Kern.Playground` (or any scaffolded Inertia app):

```bash
npm ci
npm run types:check
npm run check
npm run build
```

Check environment diagnostics at any time with:

```bash
kern info
```
