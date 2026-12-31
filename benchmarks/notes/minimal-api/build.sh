#!/usr/bin/env bash
set -euo pipefail

DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
dotnet publish "$DIR/Notes.MinimalApi/Notes.MinimalApi.csproj" -c Release -o "$DIR/out" --nologo
