#!/usr/bin/env bash
set -euo pipefail

DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
export DATABASE_URL="postgres://${PG_USER:-postgres}:${PG_PASSWORD:-postgres}@${PG_HOST:-127.0.0.1}:${PG_PORT:-5432}/${PG_DATABASE:-notes_laravel_dev}?sslmode=disable"
export DB_MAX_CONNECTIONS=32
export APP_KEY="${APP_KEY:-base64:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=}"
export APP_ENV="production"
export APP_DEBUG="false"
export LOG_LEVEL="warning"
export OTEL_SDK_DISABLED="true"
export SESSION_DRIVER="database"
export CACHE_STORE="memory"
(cd "$DIR" && exec "$DIR/bin/notes" migrate --force)
