#!/usr/bin/env bash
set -euo pipefail

DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
export ConnectionStrings__Notes="Host=${PG_HOST:-127.0.0.1};Port=${PG_PORT:-5432};Username=${PG_USER:-postgres};Password=${PG_PASSWORD:-postgres};Database=${PG_DATABASE:-notes_minimal_dev};Maximum Pool Size=32"
export ASPNETCORE_URLS="http://0.0.0.0:${PORT:-5003}"
export ASPNETCORE_ENVIRONMENT="Production"
export Logging__LogLevel__Default="Warning"
exec dotnet "$DIR/out/Notes.MinimalApi.dll"
