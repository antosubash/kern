# Initial Framework Foundation

- Added `Kern.Core` with explicit single-file wiring (`KernOptions`, `KernApp`), aggregate startup validation (`KernStartupException`), native ASP.NET Core Blazor SSR / validation / health check defaults, `KernRouteInspector`, and built-in `list` and `route:list` console commands.
- Added `Kern.Inertia` with the Inertia v3 server protocol (`Inertia.Render`, composable `InertiaProp`, `KernInertiaMiddleware`, embedded root HTML template) and `KernVite` dev/manifest asset integration.
- Added `Kern.Cli` (`kern` global tool) built on `Spectre.Console` and `Spectre.Console.Cli` with `new`, `dev`, `info`, and app command passthrough (`route:list`, `list`).
- Added `samples/Kern.Playground` exercising both Blazor SSR (`/ssr`, minimal CSS, zero JS) and Inertia v3 + React 19 + Vite 8 + Tailwind 4 + Biome 2.
- Added `tests/Kern.Tests` (xUnit v3) covering startup validation, routing, Blazor SSR, request validation, Inertia protocol/props, Vite manifest handling, CLI commands/scaffolding, and a plain-request benchmark against raw ASP.NET Core Minimal APIs.
- Enabled strict linting (`net11.0`, `AnalysisLevel=latest-all`, `TreatWarningsAsErrors=true`, `BannedApiAnalyzers`, strict TypeScript 7, strict Biome 2) and a hard 600-line file cap.
