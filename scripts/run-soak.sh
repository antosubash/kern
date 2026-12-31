#!/usr/bin/env bash
set -euo pipefail

export PATH="$HOME/.dotnet:$PATH"
export DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}"

SOAK_JOB_COUNT="${KERN_SOAK_JOB_COUNT:-100000}"
SOAK_WORKERS="${KERN_SOAK_WORKERS:-8}"
PG_PORT="${KERN_SOAK_PG_PORT:-5433}"
REDIS_PORT="${KERN_SOAK_REDIS_PORT:-6380}"
PG_CONTAINER="kern-pg-soak"
REDIS_CONTAINER="kern-redis-soak"

if ! [[ "$SOAK_JOB_COUNT" =~ ^[1-9][0-9]*$ ]]; then
  echo "ERROR: KERN_SOAK_JOB_COUNT must be a positive integer (got '$SOAK_JOB_COUNT')." >&2
  exit 1
fi

if ! [[ "$SOAK_WORKERS" =~ ^[1-9][0-9]*$ ]]; then
  echo "ERROR: KERN_SOAK_WORKERS must be a positive integer (got '$SOAK_WORKERS')." >&2
  exit 1
fi

STARTED_PG=0
STARTED_REDIS=0

cleanup() {
  local exit_code=$?
  if (( STARTED_PG == 1 )); then
    docker rm -f "$PG_CONTAINER" >/dev/null 2>&1 || true
  fi
  if (( STARTED_REDIS == 1 )); then
    docker rm -f "$REDIS_CONTAINER" >/dev/null 2>&1 || true
  fi
  exit "$exit_code"
}
trap cleanup EXIT

if [[ -z "${KERN_TEST_POSTGRES_URL:-}" ]]; then
  docker rm -f "$PG_CONTAINER" >/dev/null 2>&1 || true
  echo "Starting isolated soak PostgreSQL container '$PG_CONTAINER' on 127.0.0.1:${PG_PORT}..."
  docker run -d \
    --name "$PG_CONTAINER" \
    -e POSTGRES_USER=kern \
    -e POSTGRES_PASSWORD=kern \
    -e POSTGRES_DB=kern \
    -p "127.0.0.1:${PG_PORT}:5432" \
    postgres:17-alpine \
    -c max_connections=200 >/dev/null
  STARTED_PG=1

  ready=0
  for _ in $(seq 1 60); do
    if docker exec "$PG_CONTAINER" pg_isready -U kern -d kern >/dev/null 2>&1; then
      ready=1
      break
    fi
    sleep 0.5
  done
  if (( ready != 1 )); then
    echo "ERROR: PostgreSQL soak container failed to become ready." >&2
    exit 1
  fi

  export KERN_TEST_POSTGRES_URL="Host=127.0.0.1;Port=${PG_PORT};Database=kern;Username=kern;Password=kern"
  export KERN_SOAK_PG_CONTAINER="$PG_CONTAINER"
fi

if [[ -z "${KERN_TEST_REDIS_URL:-}" ]]; then
  docker rm -f "$REDIS_CONTAINER" >/dev/null 2>&1 || true
  echo "Starting isolated soak Redis container '$REDIS_CONTAINER' on 127.0.0.1:${REDIS_PORT}..."
  docker run -d \
    --name "$REDIS_CONTAINER" \
    -p "127.0.0.1:${REDIS_PORT}:6379" \
    redis:7-alpine >/dev/null
  STARTED_REDIS=1

  ready=0
  for _ in $(seq 1 60); do
    if docker exec "$REDIS_CONTAINER" redis-cli ping >/dev/null 2>&1; then
      ready=1
      break
    fi
    sleep 0.5
  done
  if (( ready != 1 )); then
    echo "ERROR: Redis soak container failed to become ready." >&2
    exit 1
  fi

  export KERN_TEST_REDIS_URL="127.0.0.1:${REDIS_PORT}"
fi

export KERN_SOAK_JOB_COUNT="$SOAK_JOB_COUNT"
export KERN_SOAK_WORKERS="$SOAK_WORKERS"

echo "Building Kern.Tests in Release mode..."
dotnet build tests/Kern.Tests/Kern.Tests.csproj -c Release -warnaserror

echo "Running Rule 24 soak suite (jobs=${KERN_SOAK_JOB_COUNT}, workers=${KERN_SOAK_WORKERS}, pgContainer=${KERN_SOAK_PG_CONTAINER:-none})..."
dotnet test \
  --project tests/Kern.Tests/Kern.Tests.csproj \
  -c Release \
  --no-build \
  -- \
  --filter-trait "Category=Soak" \
  --output Detailed
