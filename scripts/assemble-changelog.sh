#!/usr/bin/env bash
set -euo pipefail

version=""

while (( $# > 0 )); do
  case "$1" in
    --dry-run)
      shift
      ;;
    --version)
      if (( $# < 2 )) || [[ -z "$2" ]]; then
        printf 'ERROR: --version requires a non-empty value.\n' >&2
        exit 2
      fi
      version="$2"
      shift 2
      ;;
    --version=*)
      version="${1#--version=}"
      if [[ -z "$version" ]]; then
        printf 'ERROR: --version requires a non-empty value.\n' >&2
        exit 2
      fi
      shift
      ;;
    *)
      printf 'ERROR: Unknown argument: %s\n' "$1" >&2
      printf 'Usage: %s [--dry-run] [--version <ver>]\n' "$0" >&2
      exit 2
      ;;
  esac
done

if [[ -z "$version" ]]; then
  if [[ -f "Directory.Build.props" ]]; then
    version="$(sed -n 's/.*<VersionPrefix>\([^<]*\)<\/VersionPrefix>.*/\1/p' Directory.Build.props | head -n 1 | tr -d '[:space:]')"
  fi
  if [[ -z "$version" ]]; then
    version="unreleased"
  fi
fi

if [[ ! -d "changelog.d" ]]; then
  printf 'ERROR: changelog.d/ directory does not exist.\n' >&2
  exit 1
fi

mapfile -d '' -t fragments < <(find changelog.d -maxdepth 1 -type f -name '*.md' -print0 | LC_ALL=C sort -z)

if (( ${#fragments[@]} == 0 )); then
  printf 'ERROR: No .md fragments found in changelog.d/.\n' >&2
  exit 1
fi

for file in "${fragments[@]}"; do
  if [[ -z "$(tr -d '[:space:]' < "$file")" ]]; then
    printf 'ERROR: Changelog fragment is empty: %s\n' "$file" >&2
    exit 1
  fi
done

printf '## Release %s\n' "$version"

for file in "${fragments[@]}"; do
  printf '\n'
  cat "$file"
  # Ensure each fragment ends with a newline before the next separator.
  if [[ -n "$(tail -c 1 "$file")" ]]; then
    printf '\n'
  fi
done
