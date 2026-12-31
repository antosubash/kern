#!/usr/bin/env bash
set -euo pipefail

export PATH="$HOME/.dotnet:$PATH"
export DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}"

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
PROJECT="$REPO_ROOT/tools/Kern.LoadTest/Kern.LoadTest.csproj"
CONFIGURATION="${CONFIGURATION:-Release}"

cd "$REPO_ROOT"

is_external=0
for arg in "$@"; do
  if [[ "$arg" == "--web-urls" ]]; then
    is_external=1
    break
  fi
done

if (( is_external == 0 )) && [[ ! -f "samples/Kern.Playground/wwwroot/build/.vite/manifest.json" ]]; then
  echo "ERROR: Missing samples/Kern.Playground/wwwroot/build/.vite/manifest.json. Run 'npm ci && npm run build' inside samples/Kern.Playground first." >&2
  exit 1
fi

echo "Building Kern.LoadTest (${CONFIGURATION})..."
dotnet build "$PROJECT" -c "$CONFIGURATION" -warnaserror

echo "Running Kern multi-node load test..."
dotnet run --project "$PROJECT" -c "$CONFIGURATION" --no-build -- "$@"
