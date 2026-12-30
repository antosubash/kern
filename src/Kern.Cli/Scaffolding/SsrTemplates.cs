namespace Kern.Cli.Scaffolding;

internal static class SsrTemplates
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
            ["Components/_Imports.razor"] = ImportsRazor(rootNamespace),
            ["Components/Pages/HomePage.razor"] = HomePageRazor(appName),
            ["wwwroot/css/kern.css"] = KernCss(),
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
            When Kern.Core is published or referenced locally, add:
            <PackageReference Include="Kern.Core" Version="0.1.0" />
            and replace the WebApplication boilerplate in Program.cs with KernApp.RunAsync(args, AppOptions.Configure).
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
        /// Swap this to <c>KernApp.RunAsync(args, AppOptions.Configure)</c> when referencing Kern.Core.
        /// </summary>
        public static class AppOptions
        {
            public const string AppName = "{{appName}}";

            public static void ConfigureServices(WebApplicationBuilder builder)
            {
                builder.Services.AddHealthChecks();
                builder.Services.AddRazorComponents();
                builder.Services.AddSingleton(TimeProvider.System);
            }

            public static void ConfigureMiddleware(WebApplication app)
            {
                app.UseStatusCodePages();
                app.MapStaticAssets();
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
        $$"""
        using {{rootNamespace}}.Bootstrap;
        using {{rootNamespace}}.Components.Pages;
        using Microsoft.AspNetCore.Http.HttpResults;

        namespace {{rootNamespace}}.Handlers.Home;

        public static class HomeHandler
        {
            public static RazorComponentResult<HomePage> Show(TimeProvider timeProvider) =>
                new(new
                {
                    AppName = AppOptions.AppName,
                    ServerTimeUtc = timeProvider.GetUtcNow().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", System.Globalization.CultureInfo.InvariantCulture),
                });
        }
        """;

    private static string ImportsRazor(string rootNamespace) =>
        $$"""
        @using Microsoft.AspNetCore.Components.Web
        @using {{rootNamespace}}
        @using {{rootNamespace}}.Components
        @using {{rootNamespace}}.Components.Pages
        """;

    private static string HomePageRazor(string appName) =>
        $$"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1.0" />
            <title>{{appName}} — Kern SSR</title>
            <link rel="stylesheet" href="/css/kern.css" />
        </head>
        <body>
            <main class="shell">
                <header class="hero">
                    <p class="eyebrow">Kern · .NET 11 · Blazor SSR</p>
                    <h1>@AppName</h1>
                    <p class="subtitle">
                        Server-rendered HTML with semantic markup, responsive light &amp; dark theme,
                        and zero Node.js required.
                    </p>
                </header>

                <section class="grid" aria-label="Application details">
                    <article class="card">
                        <h2>Single-file wiring</h2>
                        <p>Configure services and middleware in <code>Bootstrap/AppOptions.cs</code>.</p>
                    </article>
                    <article class="card">
                        <h2>Explicit routes</h2>
                        <p>Map HTTP endpoints in <code>Routes/WebRoutes.cs</code> to handlers under <code>Handlers/</code>.</p>
                    </article>
                    <article class="card">
                        <h2>Health check</h2>
                        <p>Built-in readiness probe available at <a href="/up"><code>/up</code></a>.</p>
                    </article>
                </section>

                <footer class="footer">
                    <span>Rendered at @ServerTimeUtc</span>
                </footer>
            </main>
        </body>
        </html>

        @code {
            [Parameter]
            public string AppName { get; set; } = "{{appName}}";

            [Parameter]
            public string ServerTimeUtc { get; set; } = string.Empty;
        }
        """;

    private static string KernCss() =>
        """
        :root {
          color-scheme: light dark;
          --bg: #f8fafc;
          --surface: #ffffff;
          --text: #0f172a;
          --muted: #475569;
          --border: #e2e8f0;
          --accent: #0f766e;
          --radius: 0.75rem;
        }

        @media (prefers-color-scheme: dark) {
          :root {
            --bg: #0b1120;
            --surface: #111827;
            --text: #f1f5f9;
            --muted: #94a3b8;
            --border: #1e293b;
            --accent: #2dd4bf;
          }
        }

        *,
        *::before,
        *::after {
          box-sizing: border-box;
        }

        body {
          margin: 0;
          font-family: system-ui, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif;
          line-height: 1.6;
          background: var(--bg);
          color: var(--text);
        }

        .shell {
          max-width: 64rem;
          margin: 0 auto;
          padding: 4rem 1.5rem 3rem;
        }

        .eyebrow {
          margin: 0 0 0.5rem;
          font-size: 0.875rem;
          font-weight: 600;
          letter-spacing: 0.04em;
          text-transform: uppercase;
          color: var(--accent);
        }

        .hero h1 {
          margin: 0;
          font-size: clamp(2rem, 5vw, 3.25rem);
          line-height: 1.1;
        }

        .subtitle {
          max-width: 42rem;
          margin: 1rem 0 0;
          color: var(--muted);
          font-size: 1.125rem;
        }

        .grid {
          display: grid;
          grid-template-columns: repeat(auto-fit, minmax(15rem, 1fr));
          gap: 1.25rem;
          margin-top: 2.5rem;
        }

        .card {
          padding: 1.25rem;
          background: var(--surface);
          border: 1px solid var(--border);
          border-radius: var(--radius);
        }

        .card h2 {
          margin: 0 0 0.5rem;
          font-size: 1.1rem;
        }

        .card p {
          margin: 0;
          color: var(--muted);
        }

        code {
          font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace;
          font-size: 0.9em;
        }

        a {
          color: var(--accent);
        }

        .footer {
          margin-top: 3rem;
          padding-top: 1.25rem;
          border-top: 1px solid var(--border);
          color: var(--muted);
          font-size: 0.875rem;
        }
        """;

    private static string AgentsMd(string appName) =>
        $$"""
        # {{appName}} — Agent Instructions

        This is a **Kern** .NET 11 Blazor SSR monolith application. Zero Node.js is required.

        ## Layout

        - `Bootstrap/AppOptions.cs` — single-file service and middleware wiring.
        - `Routes/WebRoutes.cs` — explicit HTTP route definitions.
        - `Handlers/` — resource-oriented endpoint handlers returning `RazorComponentResult<T>`.
        - `Components/Pages/` — Blazor SSR components (semantic HTML, minimal CSS, zero JS).
        - `wwwroot/css/kern.css` — responsive light/dark stylesheet using `prefers-color-scheme`.

        ## Commands

        - `dotnet build -warnaserror` — compile and check warnings/analyzers.
        - `kern dev` — start the development server with hot reload (`dotnet watch`).
        - `kern info` — display Kern, .NET SDK, and project diagnostics.
        """;

    private static string GettingStartedMd(string appName) =>
        $$"""
        # Getting Started with {{appName}} (Blazor SSR)

        ## Prerequisites

        - .NET 11 SDK

        ## Run locally

        ```bash
        kern dev
        ```

        Or directly with the .NET CLI:

        ```bash
        dotnet watch run
        ```

        Visit the printed URL to view `HomePage.razor`, or `/up` for the health check endpoint.
        """;
}
