#!/usr/bin/env bash
set -euo pipefail

DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
export PATH="${HOME}/go127/go/bin:${PATH}"
export GOTOOLCHAIN=local
mkdir -p "$DIR/bin"
(cd "$DIR" && go build -o "$DIR/bin/notes" .)
