namespace Kern.Cli.Scaffolding;

internal static class SsrTemplates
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
            ["Properties/launchSettings.json"] = LaunchSettingsJson(),
            ["Program.cs"] = ProgramCs(rootNamespace),
            ["Bootstrap/AppOptions.cs"] = AppOptionsCs(appName, rootNamespace, resolvedFeatures),
            ["Routes/WebRoutes.cs"] = WebRoutesCs(rootNamespace),
            ["Routes/ApiRoutes.cs"] = PresetTemplates.BuildApiRoutesCs(rootNamespace, resolvedFeatures),
            ["Handlers/Home/HomeHandler.cs"] = HomeHandlerCs(rootNamespace),
            ["Components/_Imports.razor"] = ImportsRazor(rootNamespace),
            ["Components/Pages/HomePage.razor"] = HomePageRazor(appName),
            ["wwwroot/css/kern.css"] = KernCss(),
            ["Dockerfile"] = ContainerTemplates.SsrDockerfile(appName),
            [".dockerignore"] = ContainerTemplates.DockerIgnore(),
            ["AGENTS.md"] = AgentsMd(appName),
            ["CLAUDE.md"] = "@AGENTS.md\n",
        };

        PresetTemplates.AddPresetFiles(files, rootNamespace, resolvedFeatures);
        return files;
    }

    internal static string LaunchSettingsJson() =>
        """
        {
          "$schema": "https://json.schemastore.org/launchsettings.json",
          "profiles": {
            "http": {
              "commandName": "Project",
              "dotnetRunMessages": true,
              "launchBrowser": false,
              "applicationUrl": "http://localhost:5178",
              "environmentVariables": {
                "ASPNETCORE_ENVIRONMENT": "Development"
              }
            }
          }
        }
        """;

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
                <PackageReference Include="Kern.Verify" Version="{{packageVersion}}" />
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
        if (!features.HasAny)
        {
            return $$"""
                using Kern.Core;
                using Kern.Verify;
                using {{rootNamespace}}.Routes;

                namespace {{rootNamespace}}.Bootstrap;

                /// <summary>
                /// Single-file application wiring for {{appName}}.
                /// </summary>
                public static class AppOptions
                {
                    public const string AppName = "{{appName}}";

                    public static KernOptions Create() =>
                        new()
                        {
                            AppName = AppName,
                            HealthPath = "/up",
                            ReadinessPath = "/ready",
                            EnableRazorComponents = true,
                            EnableStaticAssets = true,
                            Packages =
                            {
                                new KernVerifyPackage(),
                            },
                            Routes =
                            {
                                Web = WebRoutes.Map,
                                Api = ApiRoutes.Map,
                            },
                        };
                }
                """;
        }

        string usings = PresetTemplates.BuildAppOptionsUsings(rootNamespace, features, includeInertia: false);
        string databaseUrlSetup = PresetTemplates.BuildDatabaseUrlSetup(features);
        string packageWiring = PresetTemplates.BuildPackageWiring(features);
        string configureServicesBody = PresetTemplates.BuildConfigureServicesStatements(features);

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
                        EnableRazorComponents = true,
                        EnableStaticAssets = true,
                        ConfigureServices = static services =>
                        {
                            // Call AddValidation in the app assembly so ValidationsGenerator emits metadata for app DTOs.
            {{configureServicesBody}}
                        },
                    };

            {{packageWiring}}        options.Packages.Add(new KernVerifyPackage());

                    options.Routes.Web = WebRoutes.Map;
                    options.Routes.Api = ApiRoutes.Map;

                    return options;
                }
            }

            """;
    }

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
        using {{rootNamespace}}.Bootstrap;
        using {{rootNamespace}}.Components.Pages;
        using Microsoft.AspNetCore.Http.HttpResults;

        namespace {{rootNamespace}}.Handlers.Home;

        public static class HomeHandler
        {
            public static RazorComponentResult<HomePage> Show(TimeProvider timeProvider)
            {
                ArgumentNullException.ThrowIfNull(timeProvider);

                return new RazorComponentResult<HomePage>(
                    new
                    {
                        AppName = AppOptions.AppName,
                        ServerTimeUtc = timeProvider.GetUtcNow().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture),
                    });
            }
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
                        <p>Configure packages, services, and routes in <code>Bootstrap/AppOptions.cs</code>.</p>
                    </article>
                    <article class="card">
                        <h2>Explicit routes</h2>
                        <p>Map endpoints in <code>Routes/WebRoutes.cs</code> and <code>Routes/ApiRoutes.cs</code> to handlers under <code>Handlers/</code>.</p>
                    </article>
                    <article class="card">
                        <h2>Health &amp; readiness</h2>
                        <p>Liveness at <a href="/up"><code>/up</code></a> and readiness at <a href="/ready"><code>/ready</code></a>.</p>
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

        Read the bundled framework guides in `docs/kern/` before adding features or wiring packages.

        ## Layout

        - `{{appName}}.slnx` — XML solution file.
        - `Program.cs` — single-binary entry point calling `KernApp.RunAsync(args, AppOptions.Create())`.
        - `Bootstrap/AppOptions.cs` — single-file wiring for `KernOptions`, `IKernPackage` modules, routes, and commands.
        - `Routes/WebRoutes.cs` — explicit web HTTP route definitions.
        - `Routes/ApiRoutes.cs` — explicit `/api` endpoint definitions (including `/api/ping`).
        - `Handlers/` — resource-oriented endpoint handlers returning `RazorComponentResult<T>`.
        - `Components/Pages/` — Blazor SSR components (semantic HTML, minimal CSS, zero JS).
        - `wwwroot/css/kern.css` — responsive light/dark stylesheet using `prefers-color-scheme`.
        - `docs/kern/` — version-matched Kern framework reference guides.

        ## Commands

        - `dotnet build -warnaserror` — compile and check warnings/analyzers.
        - `dotnet run -- route:list` (or `kern route:list`) — list registered routes from the single app binary.
        - `dotnet run -- doctor` (or `kern doctor`) — check backing-service connectivity and configuration sanity (redacted).
        - `kern verify` — run build, format, and framework verification checks.
        - `kern dev` — start the development server with hot reload (`dotnet watch`).
        - `kern info` — display Kern, .NET SDK, and project diagnostics.
        """;
}
