namespace Kern.Cli.Scaffolding;

internal static class InertiaTemplates
{
    public static IReadOnlyDictionary<string, string> Build(
        string appName,
        string rootNamespace,
        string packageVersion,
        ScaffoldFeatures? features = null)
    {
        ScaffoldFeatures resolvedFeatures = features ?? ScaffoldFeatures.None;
        Dictionary<string, string> files = new(StringComparer.Ordinal)
        {
            [$"{appName}.slnx"] = Slnx(appName),
            [$"{appName}.csproj"] = Csproj(rootNamespace, packageVersion, resolvedFeatures),
            ["Properties/launchSettings.json"] = SsrTemplates.LaunchSettingsJson(),
            ["Program.cs"] = ProgramCs(rootNamespace),
            ["Bootstrap/AppOptions.cs"] = AppOptionsCs(appName, rootNamespace, resolvedFeatures),
            ["Models/HomeProps.cs"] = HomePropsCs(rootNamespace),
            ["Routes/WebRoutes.cs"] = WebRoutesCs(rootNamespace),
            ["Routes/ApiRoutes.cs"] = PresetTemplates.BuildApiRoutesCs(rootNamespace, resolvedFeatures),
            ["Handlers/Home/HomeHandler.cs"] = HomeHandlerCs(rootNamespace),
            ["Resources/views/app.html"] = AppHtml(),
            ["Resources/css/app.css"] = AppCss(),
            ["Resources/js/app.tsx"] = AppTsx(),
            ["Resources/js/lib/useKernLive.ts"] = InertiaRealtimeTemplates.UseKernLiveTs(),
            ["Resources/js/vite-env.d.ts"] = "/// <reference types=\"vite/client\" />\n",
            ["Resources/js/pages/Home.tsx"] = HomeTsx(appName),
            ["package.json"] = PackageJson(appName),
            ["vite.config.ts"] = ViteConfigTs(),
            ["tsconfig.json"] = TsConfigJson(),
            ["biome.json"] = BiomeJson(),
            ["Dockerfile"] = ContainerTemplates.InertiaDockerfile(appName),
            [".dockerignore"] = ContainerTemplates.DockerIgnore(),
            ["AGENTS.md"] = AgentsMd(appName),
            ["CLAUDE.md"] = "@AGENTS.md\n",
        };

        PresetTemplates.AddPresetFiles(files, rootNamespace, resolvedFeatures);
        return files;
    }

    private static string Slnx(string appName) =>
        $$"""
        <Solution>
          <Project Path="{{appName}}.csproj" />
        </Solution>
        """;

    private static string Csproj(string rootNamespace, string packageVersion, ScaffoldFeatures features)
    {
        string extraPackages = PresetTemplates.BuildPackageReferences(features, packageVersion);
        return $$"""
            <Project Sdk="Microsoft.NET.Sdk.Web">

              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <RootNamespace>{{rootNamespace}}</RootNamespace>
                <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
              </PropertyGroup>

              <ItemGroup>
                <PackageReference Include="Kern.Core" Version="{{packageVersion}}" />
                <PackageReference Include="Kern.Inertia" Version="{{packageVersion}}" />
                <PackageReference Include="Kern.Verify" Version="{{packageVersion}}" />
                <PackageReference Include="Kern.Generators" Version="{{packageVersion}}" PrivateAssets="all" />
            {{extraPackages}}  </ItemGroup>

            </Project>
            """;
    }

    private static string ProgramCs(string rootNamespace) =>
        $$"""
        using Kern.Core;
        using {{rootNamespace}}.Bootstrap;

        return await KernApp.RunAsync(args, AppOptions.Create());
        """;

    private static string AppOptionsCs(string appName, string rootNamespace, ScaffoldFeatures features)
    {
        string usings = PresetTemplates.BuildAppOptionsUsings(rootNamespace, features, includeInertia: true);
        string databaseUrlSetup = PresetTemplates.BuildDatabaseUrlSetup(features);
        string packageWiring = PresetTemplates.BuildPackageWiring(features);
        string configureServicesBody = PresetTemplates.BuildConfigureServicesStatements(features);
        string configureServices = features.HasAny
            ? $$"""
                        ConfigureServices = static services =>
                        {
                            // Call AddValidation in the app assembly so ValidationsGenerator emits metadata for app DTOs.
                {{configureServicesBody}}
                        },

                """
            : string.Empty;

        return $$"""
            {{usings}}

            namespace {{rootNamespace}}.Bootstrap;

            /// <summary>
            /// Single-file application wiring for {{appName}}.
            /// </summary>
            public static class AppOptions
            {
                public const string AppName = "{{appName}}";

                public static KernOptions Create()
                {
            {{databaseUrlSetup}}        KernOptions options = new()
                    {
                        AppName = AppName,
                        HealthPath = "/up",
                        ReadinessPath = "/ready",
            {{configureServices}}        };

            {{packageWiring}}        options.Packages.Add(new KernInertiaPackage(static inertia =>
                    {
                        inertia.DefaultTitle = AppName;
                        inertia.UseVite = true;
                        inertia.Vite.EntryPoint = "Resources/js/app.tsx";
                        inertia.Share = static (_, _) => Task.FromResult(new InertiaProps
                        {
                            ["appName"] = AppName,
                        });
                    }));
                    options.Packages.Add(new KernVerifyPackage());

                    options.Routes.Web = WebRoutes.Map;
                    options.Routes.Api = ApiRoutes.Map;

                    return options;
                }
            }

            """;
    }

    private static string HomePropsCs(string rootNamespace) =>
        $$"""
        using Kern.Inertia;

        namespace {{rootNamespace}}.Models;

        [KernProps]
        public sealed record HomeProps(string AppName, string ServerTimeUtc);
        """;

    private static string WebRoutesCs(string rootNamespace) =>
        $$"""
        using {{rootNamespace}}.Handlers.Home;

        namespace {{rootNamespace}}.Routes;

        public static class WebRoutes
        {
            public static void Map(IEndpointRouteBuilder endpoints)
            {
                ArgumentNullException.ThrowIfNull(endpoints);

                endpoints.MapGet("/", HomeHandler.Show)
                    .WithName("home");
            }
        }
        """;

    private static string HomeHandlerCs(string rootNamespace) =>
        $$"""
        using System.Globalization;
        using Kern.Inertia;
        using {{rootNamespace}}.Bootstrap;

        namespace {{rootNamespace}}.Handlers.Home;

        public static class HomeHandler
        {
            public static IResult Show(TimeProvider timeProvider)
            {
                ArgumentNullException.ThrowIfNull(timeProvider);

                return Kern.Inertia.Inertia.Render(
                    "Home",
                    new InertiaProps
                    {
                        ["appName"] = AppOptions.AppName,
                        ["serverTimeUtc"] = timeProvider.GetUtcNow().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture),
                    });
            }
        }
        """;

    private static string AppHtml() =>
        """
        <!DOCTYPE html>
        <html lang="en">
        <head>
          <meta charset="utf-8" />
          <meta name="viewport" content="width=device-width, initial-scale=1.0" />
          <title>{{title}}</title>
          {{head}}
        </head>
        <body class="bg-slate-50 text-slate-900 antialiased dark:bg-slate-950 dark:text-slate-100">
          {{body}}
        </body>
        </html>
        """;

    private static string AppCss() =>
        """
        @import "tailwindcss";

        """;

    private static string AppTsx() =>
        """
        import "../css/app.css";
        import { createInertiaApp } from "@inertiajs/react";
        import type { ComponentType } from "react";
        import { createRoot } from "react-dom/client";

        type PageModule = {
          default: ComponentType<Record<string, unknown>>;
        };

        const pages = import.meta.glob<PageModule>("./pages/**/*.tsx", { eager: true });

        createInertiaApp({
          resolve: (name) => {
            const page = pages[`./pages/${name}.tsx`];
            if (!page) {
              throw new Error(`Inertia page not found: ${name}`);
            }
            return page;
          },
          setup({ el, App, props }) {
            createRoot(el).render(<App {...props} />);
          },
        });

        """;

    private static string HomeTsx(string appName) =>
        $$"""
        interface HomeProps {
          readonly appName: string;
          readonly serverTimeUtc: string;
        }

        export default function Home({ appName = "{{appName}}", serverTimeUtc }: HomeProps) {
          return (
            <main className="mx-auto max-w-5xl px-6 py-16">
              <header>
                <p className="text-sm font-semibold uppercase tracking-wide text-teal-600 dark:text-teal-400">
                  Kern · .NET 11 · Inertia v3
                </p>
                <h1 className="mt-2 text-4xl font-bold tracking-tight sm:text-5xl">{appName}</h1>
                <p className="mt-4 max-w-2xl text-lg text-slate-600 dark:text-slate-300">
                  React 19, TypeScript 7, Vite 8, Tailwind 4, and Biome 2 wired directly to ASP.NET Core
                  Minimal APIs.
                </p>
              </header>

              <section className="mt-10 grid gap-5 sm:grid-cols-3" aria-label="Application architecture">
                <article className="rounded-xl border border-slate-200 bg-white p-5 dark:border-slate-800 dark:bg-slate-900">
                  <h2 className="font-semibold">Single-file wiring</h2>
                  <p className="mt-2 text-sm text-slate-600 dark:text-slate-400">
                    Configure packages, services, and routes in <code>Bootstrap/AppOptions.cs</code>.
                  </p>
                </article>
                <article className="rounded-xl border border-slate-200 bg-white p-5 dark:border-slate-800 dark:bg-slate-900">
                  <h2 className="font-semibold">Explicit routes</h2>
                  <p className="mt-2 text-sm text-slate-600 dark:text-slate-400">
                    Map routes in <code>Routes/WebRoutes.cs</code> and <code>Routes/ApiRoutes.cs</code> to
                    handlers in <code>Handlers/</code>.
                  </p>
                </article>
                <article className="rounded-xl border border-slate-200 bg-white p-5 dark:border-slate-800 dark:bg-slate-900">
                  <h2 className="font-semibold">Health &amp; readiness</h2>
                  <p className="mt-2 text-sm text-slate-600 dark:text-slate-400">
                    Liveness at{" "}
                    <a className="text-teal-600 underline dark:text-teal-400" href="/up">
                      /up
                    </a>{" "}
                    and readiness at{" "}
                    <a className="text-teal-600 underline dark:text-teal-400" href="/ready">
                      /ready
                    </a>
                    .
                  </p>
                </article>
              </section>

              <footer className="mt-12 border-t border-slate-200 pt-5 text-sm text-slate-500 dark:border-slate-800 dark:text-slate-400">
                Rendered at {serverTimeUtc}
              </footer>
            </main>
          );
        }

        """;

    private static string PackageJson(string appName)
    {
        string normalizedPackageName = appName.ToUpperInvariant() is { Length: > 0 }
            ? string.Concat(appName.Select(static c => char.IsAsciiLetterUpper(c) ? char.ToLowerInvariant(c) : c))
            : "kern-app";

        return $$"""
        {
          "name": "{{normalizedPackageName}}",
          "private": true,
          "type": "module",
          "scripts": {
            "dev": "vite",
            "build": "vite build",
            "types:check": "tsc --noEmit",
            "check": "biome check --error-on-warnings Resources vite.config.ts"
          },
          "dependencies": {
            "@inertiajs/react": "^3.12.0",
            "@microsoft/signalr": "^11.0.0",
            "react": "^19.3.1",
            "react-dom": "^19.3.1"
          },
          "devDependencies": {
            "@biomejs/biome": "^2.6.12",
            "@tailwindcss/vite": "^4.3.5",
            "@types/react": "^19.3.4",
            "@types/react-dom": "^19.3.0",
            "@vitejs/plugin-react": "^6.4.0",
            "tailwindcss": "^4.3.5",
            "typescript": "^7.1.2",
            "vite": "^8.4.6"
          }
        }
        """;
    }

    private static string ViteConfigTs() =>
        """
        import tailwindcss from "@tailwindcss/vite";
        import react from "@vitejs/plugin-react";
        import { defineConfig } from "vite";

        export default defineConfig({
          base: "/build/",
          plugins: [react(), tailwindcss()],
          build: {
            outDir: "wwwroot/build",
            emptyOutDir: true,
            manifest: true,
            rollupOptions: {
              input: "Resources/js/app.tsx",
            },
          },
        });

        """;

    private static string TsConfigJson() =>
        """
        {
          "compilerOptions": {
            "target": "ES2023",
            "module": "ESNext",
            "moduleResolution": "Bundler",
            "jsx": "react-jsx",
            "lib": ["ES2023", "DOM", "DOM.Iterable"],
            "strict": true,
            "noUncheckedIndexedAccess": true,
            "exactOptionalPropertyTypes": true,
            "noImplicitReturns": true,
            "noFallthroughCasesInSwitch": true,
            "noUnusedLocals": true,
            "noUnusedParameters": true,
            "noPropertyAccessFromIndexSignature": true,
            "verbatimModuleSyntax": true,
            "erasableSyntaxOnly": true,
            "skipLibCheck": true,
            "noEmit": true
          },
          "include": ["Resources/js/**/*.ts", "Resources/js/**/*.tsx", "vite.config.ts"]
        }
        """;

    private static string BiomeJson() =>
        """
        {
          "$schema": "https://biomejs.dev/schemas/2.6.12/schema.json",
          "files": {
            "ignoreUnknown": true,
            "includes": ["**", "!wwwroot/build", "!node_modules", "!bin", "!obj"]
          },
          "formatter": {
            "enabled": true,
            "indentStyle": "space",
            "indentWidth": 2,
            "lineWidth": 100
          },
          "javascript": {
            "formatter": {
              "quoteStyle": "double",
              "semicolons": "always"
            }
          },
          "css": {
            "parser": {
              "tailwindDirectives": true
            }
          },
          "linter": {
            "enabled": true,
            "rules": {
              "preset": "recommended",
              "suspicious": {
                "noExplicitAny": "error",
                "noConsole": "error",
                "noDebugger": "error"
              },
              "style": {
                "noNonNullAssertion": "error",
                "useImportType": "error",
                "useConst": "error"
              },
              "correctness": {
                "noUnusedImports": "error",
                "noUnusedVariables": "error"
              },
              "a11y": {
                "useButtonType": "error",
                "useAltText": "error",
                "noLabelWithoutControl": "error"
              }
            }
          }
        }

        """;

    private static string AgentsMd(string appName) =>
        $$$"""
        # {{{appName}}} — Agent Instructions

        This is a **Kern** .NET 11 application using **Inertia v3 + React 19 + TypeScript 7 + Vite 8 + Tailwind 4 + Biome 2**.

        Read the bundled framework guides in `docs/kern/` before adding features or wiring packages.

        ## Layout

        - `{{{appName}}}.slnx` — XML solution file.
        - `Program.cs` — single-binary entry point calling `KernApp.RunAsync(args, AppOptions.Create())`.
        - `Bootstrap/AppOptions.cs` — single-file wiring for `KernOptions`, `IKernPackage` modules (including `KernInertiaPackage`), routes, and commands.
        - `Models/` — typed DTOs and `[KernProps]` records for compile-time TypeScript `.d.ts` generation via `Kern.Generators`.
        - `Routes/WebRoutes.cs` — explicit web HTTP route definitions.
        - `Routes/ApiRoutes.cs` — explicit `/api` endpoint definitions (including `/api/ping`).
        - `Handlers/` — resource-oriented endpoint handlers returning `Kern.Inertia.Inertia.Render(...)`.
        - `Resources/views/app.html` — root Inertia HTML shell (`{{title}}`, `{{head}}`, `{{body}}`).
        - `Resources/css/app.css` — Tailwind 4 stylesheet entry.
        - `Resources/js/app.tsx` — Inertia React bootstrap.
        - `Resources/js/lib/useKernLive.ts` — SignalR client hook bridging `.Live(...)` Inertia props.
        - `Resources/js/pages/` — typed React page components.
        - `docs/kern/` — version-matched Kern framework reference guides.

        ## Commands

        - `dotnet build -warnaserror` — compile and check warnings/analyzers.
        - `dotnet run -- route:list` (or `kern route:list`) — list registered routes from the single app binary.
        - `dotnet run -- doctor` (or `kern doctor`) — check backing-service connectivity and configuration sanity (redacted).
        - `npm install` — install frontend dependencies.
        - `npm run types:check` — strict TypeScript 7 type checking.
        - `npm run check` — strict Biome 2 lint and format check (`--error-on-warnings`).
        - `npm run build` — build Vite assets into `wwwroot/build`.
        - `kern verify` — run build, format, frontend, and framework verification checks.
        - `kern dev` — run ASP.NET Core (`dotnet watch`) and Vite concurrently.
        - `kern info` — display Kern, .NET SDK, and project diagnostics.
        """;
}
