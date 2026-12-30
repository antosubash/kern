#!/usr/bin/env bash
set -euo pipefail

# Emits code=true or code=false for GitHub Actions output gating.
# Reads file paths from stdin, or runs git diff --name-only when two refs are passed.

files=""
if [[ $# -eq 2 ]]; then
  files="$(git diff --name-only "$1" "$2")"
elif [[ $# -eq 0 ]]; then
  files="$(cat)"
else
  printf 'Usage: %s [<base-ref> <head-ref>]\n' "$0" >&2
  exit 2
fi

saw_any=false
code_changed=false

while IFS= read -r path; do
  [[ -z "$path" ]] && continue
  saw_any=true

  case "$path" in
    docs/*|changelog.d/*)
      ;;
    */*)
      code_changed=true
      break
      ;;
    *.md)
      ;;
    *)
      code_changed=true
      break
      ;;
  esac
done <<< "$files"

# Fail safe: empty diff (e.g., unexpected git state) still runs full CI.
if [[ "$saw_any" == "false" || "$code_changed" == "true" ]]; then
  printf 'code=true\n'
else
  printf 'code=false\n'
fi
