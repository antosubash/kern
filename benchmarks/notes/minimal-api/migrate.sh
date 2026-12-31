#!/usr/bin/env bash
set -euo pipefail

DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
export ConnectionStrings__Notes="Host=${PG_HOST:-127.0.0.1};Port=${PG_PORT:-5432};Username=${PG_USER:-postgres};Password=${PG_PASSWORD:-postgres};Database=${PG_DATABASE:-notes_minimal_dev};Maximum Pool Size=32"
exec dotnet "$DIR/out/Notes.MinimalApi.dll" migrate
