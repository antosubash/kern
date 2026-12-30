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

## Scaffolding a Project

Run the `kern` CLI (installed as a global `dotnet tool`, or invoked from this repository with `dotnet run --project src/Kern.Cli -- ...`):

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

## Directory Structure

### Blazor SSR template (`--template ssr`)

```text
my-app/
├── my-app.csproj
├── Program.cs
├── Bootstrap/AppOptions.cs
├── Routes/WebRoutes.cs
├── Handlers/Home/HomeHandler.cs
├── Components/_Imports.razor
├── Components/Pages/HomePage.razor
├── wwwroot/css/kern.css
├── AGENTS.md
├── CLAUDE.md
└── docs/kern/getting-started.md
```

### Inertia v3 template (`--template inertia`)

```text
my-app/
├── my-app.csproj
├── Program.cs
├── Bootstrap/AppOptions.cs
├── Routes/WebRoutes.cs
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
└── docs/kern/getting-started.md
```

## Single-File Wiring (`Bootstrap/AppOptions.cs`)

Scaffolded apps start with standalone `WebApplication` wiring in `Bootstrap/AppOptions.cs` and include a comment in the `.csproj` noting how to reference `Kern.Core` (and `Kern.Inertia` for Inertia apps).

When referencing `Kern.Core`, replace `Program.cs` with a single call to `KernApp.RunAsync`:

```csharp
using Kern.Core;
using MyApp.Bootstrap;

return await KernApp.RunAsync(args, AppOptions.Create());
```

And configure services, middleware, routes, and custom commands inside `Bootstrap/AppOptions.cs`:

```csharp
using Kern.Core;
using MyApp.Routes;

namespace MyApp.Bootstrap;

public static class AppOptions
{
    public static KernOptions Create() => new()
    {
        AppName = "MyApp",
        HealthPath = "/up",
        EnableRazorComponents = true,
        EnableStaticAssets = true,
        ConfigureServices = services =>
        {
            // Register application services here.
        },
        ConfigureMiddleware = app =>
        {
            app.UseStatusCodePages();
        },
        Routes =
        {
            Web = WebRoutes.Map,
            ApiPrefix = "/api",
        },
    };
}
```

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
