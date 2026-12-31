namespace Kern.Cli.Scaffolding;

internal static class ContainerTemplates
{
    public const string SdkImage = "mcr.microsoft.com/dotnet/sdk:11.0";
    public const string RuntimeImage = "mcr.microsoft.com/dotnet/aspnet:11.0-resolute-chiseled-extra";
    public const string NodeImage = "node:22-alpine";

    public static string SsrDockerfile(string appName) =>
        $$"""
        # syntax=docker/dockerfile:1

        FROM {{SdkImage}} AS build
        WORKDIR /src

        COPY ["{{appName}}.csproj", "./"]
        RUN dotnet restore "{{appName}}.csproj"

        COPY . .
        RUN dotnet publish "{{appName}}.csproj" -c Release --no-restore -o /app/publish /p:UseAppHost=false

        FROM {{RuntimeImage}} AS runtime
        WORKDIR /app

        ENV ASPNETCORE_HTTP_PORTS=8080 \
            KERN_ROLE=all

        EXPOSE 8080
        USER $APP_UID

        COPY --from=build --chown=$APP_UID:$APP_UID /app/publish .

        # Chiseled images contain no shell or curl; probe GET /up (liveness) and GET /ready (readiness) externally.
        # Override role with `-e KERN_ROLE=web|worker` or command args `--role web|worker`.
        ENTRYPOINT ["dotnet", "{{appName}}.dll"]
        """;

    public static string InertiaDockerfile(string appName) =>
        $$"""
        # syntax=docker/dockerfile:1

        FROM {{NodeImage}} AS frontend
        WORKDIR /src

        COPY package.json package-lock.json* ./
        RUN if [ -f package-lock.json ]; then npm ci; else npm install --no-audit --no-fund; fi

        COPY vite.config.ts tsconfig.json ./
        COPY Resources ./Resources
        RUN npm run build

        FROM {{SdkImage}} AS build
        WORKDIR /src

        COPY ["{{appName}}.csproj", "./"]
        RUN dotnet restore "{{appName}}.csproj"

        COPY . .
        # Copy Vite assets before publish so MapStaticAssets() hashes and embeds them in the manifest.
        COPY --from=frontend /src/wwwroot/build ./wwwroot/build
        RUN dotnet publish "{{appName}}.csproj" -c Release --no-restore -o /app/publish /p:UseAppHost=false

        FROM {{RuntimeImage}} AS runtime
        WORKDIR /app

        ENV ASPNETCORE_HTTP_PORTS=8080 \
            KERN_ROLE=all

        EXPOSE 8080
        USER $APP_UID

        COPY --from=build --chown=$APP_UID:$APP_UID /app/publish .
        # MSBuild omits dot-directories (.vite/manifest.json) and non-Content view files during dotnet publish.
        COPY --from=frontend --chown=$APP_UID:$APP_UID /src/wwwroot/build/.vite ./wwwroot/build/.vite
        COPY --from=frontend --chown=$APP_UID:$APP_UID /src/Resources/views ./Resources/views

        # Chiseled images contain no shell or curl; probe GET /up (liveness) and GET /ready (readiness) externally.
        # Override role with `-e KERN_ROLE=web|worker` or command args `--role web|worker`.
        ENTRYPOINT ["dotnet", "{{appName}}.dll"]
        """;

    public static string DockerIgnore() =>
        """
        **/.git
        **/.gitignore
        **/.github
        **/.vs
        **/.vscode
        **/.idea
        **/.env
        **/.env.*
        **/bin
        **/obj
        **/node_modules
        **/wwwroot/build
        **/*.user
        **/*.suo
        **/*.log
        **/TestResults
        Dockerfile*
        .dockerignore
        """;
}
