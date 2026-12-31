# syntax=docker/dockerfile:1

FROM node:22-alpine AS frontend
WORKDIR /app

COPY samples/Kern.Playground/package.json samples/Kern.Playground/package-lock.json ./
RUN npm ci

COPY samples/Kern.Playground/vite.config.ts samples/Kern.Playground/tsconfig.json ./
COPY samples/Kern.Playground/Resources ./Resources
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

COPY global.json Directory.Build.props Directory.Build.targets Directory.Packages.props BannedSymbols.txt .editorconfig README.md ./
COPY src/ ./src/
COPY samples/Kern.Playground/ ./samples/Kern.Playground/

# Copy Vite assets before publish so MapStaticAssets() hashes and embeds them in the manifest.
COPY --from=frontend /app/wwwroot/build ./samples/Kern.Playground/wwwroot/build

RUN dotnet restore samples/Kern.Playground/Kern.Playground.csproj
RUN dotnet publish samples/Kern.Playground/Kern.Playground.csproj -c Release --no-restore -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute-chiseled-extra AS runtime
WORKDIR /app

ENV ASPNETCORE_HTTP_PORTS=8080 \
    KERN_ROLE=all

EXPOSE 8080
USER $APP_UID

COPY --from=build --chown=$APP_UID:$APP_UID /app/publish .
# MSBuild omits dot-directories (.vite/manifest.json) and non-Content view files during dotnet publish.
COPY --from=frontend --chown=$APP_UID:$APP_UID /app/wwwroot/build/.vite ./wwwroot/build/.vite
COPY --from=frontend --chown=$APP_UID:$APP_UID /app/Resources/views ./Resources/views

# Chiseled images contain no shell or curl; probe GET /up (liveness) and GET /ready (readiness) externally.
# Override role with `-e KERN_ROLE=web|worker` or command args `--role web|worker`.
ENTRYPOINT ["dotnet", "Kern.Playground.dll"]
