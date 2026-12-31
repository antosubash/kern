#!/usr/bin/env bash
set -euo pipefail

DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
export PG_HOST="${PG_HOST:-127.0.0.1}"
export PG_PORT="${PG_PORT:-5432}"
export PG_USER="${PG_USER:-postgres}"
export PG_PASSWORD="${PG_PASSWORD:-postgres}"
export PG_DATABASE="${PG_DATABASE:-postgres}"
(cd "$DIR" && dotnet test --project "$DIR/Notes.MinimalApi.Tests/Notes.MinimalApi.Tests.csproj" -c Release)
