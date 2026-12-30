namespace Kern.Cli.Scaffolding;

internal static class InertiaTemplates
{
    public static IReadOnlyDictionary<string, string> Build(string appName, string rootNamespace)
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [$"{appName}.csproj"] = Csproj(rootNamespace),
            ["Program.cs"] = ProgramCs(rootNamespace),
            ["Bootstrap/AppOptions.cs"] = AppOptionsCs(appName, rootNamespace),
            ["Routes/WebRoutes.cs"] = WebRoutesCs(rootNamespace),
            ["Handlers/Home/HomeHandler.cs"] = HomeHandlerCs(rootNamespace),
            ["Resources/views/app.html"] = AppHtml(appName),
            ["Resources/css/app.css"] = AppCss(),
            ["Resources/js/app.tsx"] = AppTsx(),
            ["Resources/js/pages/Home.tsx"] = HomeTsx(appName),
            ["package.json"] = PackageJson(appName),
            ["vite.config.ts"] = ViteConfigTs(),
            ["tsconfig.json"] = TsConfigJson(),
            ["biome.json"] = BiomeJson(),
            ["AGENTS.md"] = AgentsMd(appName),
            ["CLAUDE.md"] = "@AGENTS.md\n",
            ["docs/kern/getting-started.md"] = GettingStartedMd(appName),
        };
    }

    private static string Csproj(string rootNamespace) =>
        $$"""
        <Project Sdk="Microsoft.NET.Sdk.Web">

          <PropertyGroup>
            <TargetFramework>net11.0</TargetFramework>
            <Nullable>enable</Nullable>
            <ImplicitUsings>enable</ImplicitUsings>
            <RootNamespace>{{rootNamespace}}</RootNamespace>
            <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
          </PropertyGroup>

          <!--
            When Kern.Core and Kern.Inertia are published or referenced locally, add:
            <PackageReference Include="Kern.Core" Version="0.1.0" />
            <PackageReference Include="Kern.Inertia" Version="0.1.0" />
            and wire Inertia middleware + KernVite in Bootstrap/AppOptions.cs.
          -->

        </Project>
        """;

    private static string ProgramCs(string rootNamespace) =>
        $$"""
        using {{rootNamespace}}.Bootstrap;
        using {{rootNamespace}}.Routes;

        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
        AppOptions.ConfigureServices(builder);

        WebApplication app = builder.Build();
        AppOptions.ConfigureMiddleware(app);
        WebRoutes.Map(app);

        await app.RunAsync();
        """;

    private static string AppOptionsCs(string appName, string rootNamespace) =>
        $$"""
        namespace {{rootNamespace}}.Bootstrap;

        /// <summary>
        /// Single-file application wiring following Kern conventions.
        /// Wire Kern.Inertia middleware and Vite manifest resolution here when referencing Kern.Inertia.
        /// </summary>
        public static class AppOptions
        {
            public const string AppName = "{{appName}}";

            public static void ConfigureServices(WebApplicationBuilder builder)
            {
                builder.Services.AddHealthChecks();
                builder.Services.AddSingleton(TimeProvider.System);
            }

            public static void ConfigureMiddleware(WebApplication app)
            {
                app.UseStatusCodePages();
                app.UseStaticFiles();
                app.MapHealthChecks("/up");
            }
        }
        """;

    private static string WebRoutesCs(string rootNamespace) =>
        $$"""
        using {{rootNamespace}}.Handlers.Home;

        namespace {{rootNamespace}}.Routes;

        public static class WebRoutes
        {
            public static void Map(IEndpointRouteBuilder endpoints)
            {
                endpoints.MapGet("/", HomeHandler.Show)
                    .WithName("home");
            }
        }
        """;

    private static string HomeHandlerCs(string rootNamespace) =>
        $$$"""
        using System.Text.Json;
        using {{{rootNamespace}}}.Bootstrap;

        namespace {{{rootNamespace}}}.Handlers.Home;

        public static class HomeHandler
        {
            private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

            public static async Task<IResult> Show(
                HttpContext context,
                TimeProvider timeProvider,
                IWebHostEnvironment environment,
                CancellationToken cancellationToken)
            {
                var page = new
                {
                    component = "Home",
                    props = new
                    {
                        appName = AppOptions.AppName,
                        serverTimeUtc = timeProvider.GetUtcNow().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", System.Globalization.CultureInfo.InvariantCulture),
                    },
                    url = context.Request.Path.Value ?? "/",
                    version = "1",
                };

                if (context.Request.Headers.ContainsKey("X-Inertia"))
                {
                    context.Response.Headers["X-Inertia"] = "true";
                    return Results.Json(page, JsonOptions);
                }

                string templatePath = Path.Combine(environment.ContentRootPath, "Resources", "views", "app.html");
                string template = await File.ReadAllTextAsync(templatePath, cancellationToken);
                string serializedPage = JsonSerializer.Serialize(page, JsonOptions);
                string encodedPage = System.Net.WebUtility.HtmlEncode(serializedPage);
                string html = template.Replace("{{INERTIA_PAGE}}", encodedPage, StringComparison.Ordinal);

                return Results.Content(html, "text/html; charset=utf-8");
            }
        }
        """;

    private static string AppHtml(string appName) =>
        $$$"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
          <meta charset="utf-8" />
          <meta name="viewport" content="width=device-width, initial-scale=1.0" />
          <title>{{{appName}}} — Kern Inertia</title>
          <script type="module" src="http://localhost:5173/@vite/client"></script>
          <script type="module" src="http://localhost:5173/Resources/js/app.tsx"></script>
        </head>
        <body class="bg-slate-50 text-slate-900 dark:bg-slate-950 dark:text-slate-100 antialiased">
          <div id="app" data-page="{{INERTIA_PAGE}}"></div>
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
        import { createRoot } from "react-dom/client";
        import type { ComponentType } from "react";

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
                  React 19, TypeScript 7, Vite 8, Tailwind 4, and Biome 2 wired directly to ASP.NET
                  Core Minimal APIs.
                </p>
              </header>

              <section
                className="mt-10 grid gap-5 sm:grid-cols-3"
                aria-label="Application architecture"
              >
                <article className="rounded-xl border border-slate-200 bg-white p-5 dark:border-slate-800 dark:bg-slate-900">
                  <h2 className="font-semibold">Single-file wiring</h2>
                  <p className="mt-2 text-sm text-slate-600 dark:text-slate-400">
                    Configure services and middleware in <code>Bootstrap/AppOptions.cs</code>.
                  </p>
                </article>
                <article className="rounded-xl border border-slate-200 bg-white p-5 dark:border-slate-800 dark:bg-slate-900">
                  <h2 className="font-semibold">Explicit routes</h2>
                  <p className="mt-2 text-sm text-slate-600 dark:text-slate-400">
                    Map routes in <code>Routes/WebRoutes.cs</code> to handlers in{" "}
                    <code>Handlers/</code>.
                  </p>
                </article>
                <article className="rounded-xl border border-slate-200 bg-white p-5 dark:border-slate-800 dark:bg-slate-900">
                  <h2 className="font-semibold">Health check</h2>
                  <p className="mt-2 text-sm text-slate-600 dark:text-slate-400">
                    Built-in readiness probe available at{" "}
                    <a className="text-teal-600 underline dark:text-teal-400" href="/up">
                      /up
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
          "formatter": {
            "enabled": true,
            "indentStyle": "space",
            "indentWidth": 2,
            "lineWidth": 100
          },
          "linter": {
            "enabled": true,
            "rules": {
              "recommended": true,
              "suspicious": {
                "noExplicitAny": "error",
                "noConsole": "error"
              },
              "style": {
                "noNonNullAssertion": "error",
                "noVar": "error",
                "useConst": "error"
              },
              "correctness": {
                "noUnusedImports": "error",
                "noUnusedVariables": "error"
              }
            }
          }
        }
        """;

    private static string AgentsMd(string appName) =>
        $$"""
        # {{appName}} — Agent Instructions

        This is a **Kern** .NET 11 application using **Inertia v3 + React 19 + TypeScript 7 + Vite 8 + Tailwind 4 + Biome 2**.

        ## Layout

        - `Bootstrap/AppOptions.cs` — single-file service and middleware wiring.
        - `Routes/WebRoutes.cs` — explicit HTTP route definitions.
        - `Handlers/` — resource-oriented endpoint handlers returning Inertia responses.
        - `Resources/views/app.html` — root Inertia HTML shell.
        - `Resources/css/app.css` — Tailwind 4 stylesheet entry.
        - `Resources/js/app.tsx` — Inertia React bootstrap.
        - `Resources/js/pages/` — typed React page components.

        ## Commands

        - `dotnet build -warnaserror` — compile and check warnings/analyzers.
        - `npm install` — install frontend dependencies.
        - `npm run types:check` — strict TypeScript 7 type checking.
        - `npm run check` — strict Biome 2 lint and format check (`--error-on-warnings`).
        - `npm run build` — build Vite assets into `wwwroot/build`.
        - `kern dev` — run ASP.NET Core (`dotnet watch`) and Vite concurrently.
        - `kern info` — display Kern, .NET SDK, and project diagnostics.
        """;

    private static string GettingStartedMd(string appName) =>
        $$"""
        # Getting Started with {{appName}} (Inertia v3)

        ## Prerequisites

        - .NET 11 SDK
        - Node.js 22+

        ## Install & run locally

        ```bash
        npm install
        kern dev
        ```

        `kern dev` starts both `dotnet watch run` and `npm run dev` with live output prefixes.
        """;
}
