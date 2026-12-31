#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"

release_version=""
output_dir=""
seen_version=false
seen_output=false

usage() {
  printf 'Usage: %s [--version <semver>] [--output <dir>]\n' "$0" >&2
}

while (( $# > 0 )); do
  case "$1" in
    --version)
      if [[ "$seen_version" == true ]]; then
        printf 'ERROR: Duplicate --version option.\n' >&2
        exit 2
      fi
      if (( $# < 2 )) || [[ -z "$2" ]] || [[ "$2" == --* ]]; then
        printf 'ERROR: --version requires a non-empty SemVer value.\n' >&2
        exit 2
      fi
      release_version="$2"
      seen_version=true
      shift 2
      ;;
    --version=*)
      if [[ "$seen_version" == true ]]; then
        printf 'ERROR: Duplicate --version option.\n' >&2
        exit 2
      fi
      release_version="${1#--version=}"
      if [[ -z "$release_version" ]]; then
        printf 'ERROR: --version requires a non-empty SemVer value.\n' >&2
        exit 2
      fi
      seen_version=true
      shift
      ;;
    --output)
      if [[ "$seen_output" == true ]]; then
        printf 'ERROR: Duplicate --output option.\n' >&2
        exit 2
      fi
      if (( $# < 2 )) || [[ -z "$2" ]] || [[ "$2" == --* ]]; then
        printf 'ERROR: --output requires a non-empty directory path.\n' >&2
        exit 2
      fi
      output_dir="$2"
      seen_output=true
      shift 2
      ;;
    --output=*)
      if [[ "$seen_output" == true ]]; then
        printf 'ERROR: Duplicate --output option.\n' >&2
        exit 2
      fi
      output_dir="${1#--output=}"
      if [[ -z "$output_dir" ]]; then
        printf 'ERROR: --output requires a non-empty directory path.\n' >&2
        exit 2
      fi
      seen_output=true
      shift
      ;;
    *)
      printf 'ERROR: Unknown argument: %s\n' "$1" >&2
      usage
      exit 2
      ;;
  esac
done

if [[ -n "$release_version" ]]; then
  bash scripts/next-version.sh --version "$release_version" > /dev/null
fi

CONFIGURATION="${CONFIGURATION:-Release}"
WORK_DIR="$(mktemp -d)"
trap 'rm -rf "$WORK_DIR"' EXIT

if [[ -n "$output_dir" ]]; then
  mkdir -p "$output_dir"
  NUPKG_DIR="$(cd "$output_dir" && pwd)"
  find "$NUPKG_DIR" -maxdepth 1 -type f -name 'Kern.*.nupkg' -delete
else
  NUPKG_DIR="$WORK_DIR/nupkgs"
  mkdir -p "$NUPKG_DIR"
fi

EXPECTED_PACKAGES=(
  Kern.Core
  Kern.Data
  Kern.Generators
  Kern.Inertia
  Kern.Jobs
  Kern.Mail
  Kern.Realtime
  Kern.AI
  Kern.Auth
  Kern.Observability
  Kern.Cache
  Kern.RateLimiting
  Kern.Storage
  Kern.Redis
  Kern.Admin
  Kern.Testing
  Kern.Verify
  Kern.Cli
)

printf '==> [1/5] Validating package list sync, changelog assembly (--dry-run), and version bump rules...\n'
python3 - "${EXPECTED_PACKAGES[@]}" <<'PY'
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

expected = sys.argv[1:]
expected_set = sorted(expected)
if len(expected_set) != len(set(expected_set)):
    sys.stderr.write("ERROR: EXPECTED_PACKAGES contains duplicate entries.\n")
    sys.exit(1)

discovered = []
for csproj in sorted(Path("src").glob("*/*.csproj")):
    tree = ET.parse(csproj)
    root = tree.getroot()
    is_packable = True
    package_id = csproj.stem
    for elem in root.iter():
        tag = elem.tag.rsplit("}", 1)[-1]
        if tag == "IsPackable" and elem.text and elem.text.strip().lower() == "false":
            is_packable = False
        elif tag == "PackageId" and elem.text and elem.text.strip():
            package_id = elem.text.strip()
    if is_packable:
        discovered.append(package_id)

discovered_set = sorted(discovered)
if discovered_set != expected_set:
    missing = sorted(set(discovered_set) - set(expected_set))
    extra = sorted(set(expected_set) - set(discovered_set))
    sys.stderr.write("ERROR: EXPECTED_PACKAGES in scripts/release-dry-run.sh is out of sync with packable src/*/*.csproj projects.\n")
    if missing:
        sys.stderr.write(f"  Missing from EXPECTED_PACKAGES: {', '.join(missing)}\n")
    if extra:
        sys.stderr.write(f"  Extra in EXPECTED_PACKAGES: {', '.join(extra)}\n")
    sys.exit(1)

expected_count = len(expected_set)
workflow_path = Path(".github/workflows/release.yml")
workflow_text = workflow_path.read_text(encoding="utf-8")
checks = [
    ("step title", r"(?:Pack|Verify) all (\d+) Kern\.\* packages"),
    ("count assertion", r'\[\[\s*"\$count"\s*!=\s*"(\d+)"\s*\]\]'),
    ("error message", r"Expected (\d+) Kern\.\*"),
]
for label, pattern in checks:
    matches = re.findall(pattern, workflow_text)
    if not matches:
        sys.stderr.write(f"ERROR: Could not find package count {label} in {workflow_path}.\n")
        sys.exit(1)
    for match in matches:
        if int(match) != expected_count:
            sys.stderr.write(
                f"ERROR: {workflow_path} {label} specifies {match} packages, expected {expected_count} to match EXPECTED_PACKAGES and src/*/*.csproj.\n"
            )
            sys.exit(1)

print(f"    OK: {expected_count} packable src/*/*.csproj projects match EXPECTED_PACKAGES and {workflow_path}.")
PY

if [[ -n "$release_version" ]]; then
  bash scripts/assemble-changelog.sh --dry-run --version "$release_version" > /dev/null
else
  bash scripts/assemble-changelog.sh --dry-run > /dev/null
fi
if git rev-parse -q --verify refs/tags/v0.0.1 > /dev/null && git rev-parse -q --verify refs/tags/v0.0.2 > /dev/null; then
  v001_notes="$(bash scripts/assemble-changelog.sh --version 0.0.1 --since none --to v0.0.1)"
  v002_notes="$(bash scripts/assemble-changelog.sh --version 0.0.2 --since v0.0.1 --to v0.0.2)"
  python3 - "$v001_notes" "$v002_notes" <<'PY'
import re
import sys

v001, v002 = sys.argv[1], sys.argv[2]

def fail(msg: str) -> None:
    sys.stderr.write(f"ERROR: {msg}\n")
    sys.exit(1)

if "Added `Kern.Core` with explicit single-file wiring" not in v001:
    fail("v0.0.1 notes missing initial Kern.Core entry.")
if re.search(r"^# ", v001, re.MULTILINE):
    fail("v0.0.1 notes contain unexpected top-level '# ' heading.")
if "https://github.com/antosubash/kern/commits/v0.0.1" not in v001:
    fail("v0.0.1 notes missing Full Changelog commits link.")

if "Kern.Admin" not in v002 or "Sometimes<T>" not in v002:
    fail("v0.0.2 notes missing expected v0.0.2 entries.")
if "Added `Kern.Core` with explicit single-file wiring" in v002:
    fail("v0.0.2 notes must not repeat v0.0.1 initial Kern.Core entry.")
if "Set initial release version to `0.0.1`" in v002:
    fail("v0.0.2 notes must not re-emit renamed v0.0.1 fragment.")
if re.search(r"^# ", v002, re.MULTILINE) or "### Added" in v002:
    fail("v0.0.2 notes contain unnormalized fragment headings.")
if "https://github.com/antosubash/kern/compare/v0.0.1...v0.0.2" not in v002:
    fail("v0.0.2 notes missing Full Changelog compare link.")
PY
fi
if bash scripts/assemble-changelog.sh --bogus > /dev/null 2>&1; then
  printf 'ERROR: assemble-changelog.sh must reject unknown flag --bogus.\n' >&2
  exit 1
fi
if bash scripts/assemble-changelog.sh --version 0.0.1 --version 0.0.2 > /dev/null 2>&1; then
  printf 'ERROR: assemble-changelog.sh must reject duplicate --version flags.\n' >&2
  exit 1
fi
printf '    OK: changelog fragments assembled cleanly.\n'

assert_next_version() {
  local expected="$1"
  shift
  local actual
  actual="$(bash scripts/next-version.sh "$@")"
  if [[ "$actual" != "$expected" ]]; then
    printf 'ERROR: next-version.sh %s returned "%s", expected "%s".\n' "$*" "$actual" "$expected" >&2
    exit 1
  fi
}

current_prefix="0.0.1"
if [[ -f "Directory.Build.props" ]]; then
  parsed_prefix="$(sed -n 's/.*<VersionPrefix>\([^<]*\)<\/VersionPrefix>.*/\1/p' Directory.Build.props | head -n 1 | tr -d '[:space:]')"
  if [[ -n "$parsed_prefix" ]]; then
    current_prefix="$parsed_prefix"
  fi
fi

assert_next_version "$current_prefix" --current none
assert_next_version "0.0.2" --current 0.0.1
assert_next_version "0.0.10" --current 0.0.9 --bump patch
assert_next_version "0.1.0" --current 0.0.9 --bump minor
assert_next_version "1.0.0" --current 0.0.9 --bump major

if bash scripts/next-version.sh --bump bogus > /dev/null 2>&1; then
  printf 'ERROR: next-version.sh --bump bogus unexpectedly succeeded.\n' >&2
  exit 1
fi
printf '    OK: next-version.sh defaults to patch (initial %s) and rejects invalid bump.\n' "$current_prefix"

printf '==> [2/5] Packing all %d Kern.* packages (%s%s)...\n' \
  "${#EXPECTED_PACKAGES[@]}" "$CONFIGURATION" "${release_version:+, version $release_version}"
pack_log="$WORK_DIR/dotnet-pack.log"
pack_args=(Kern.slnx -c "$CONFIGURATION" --no-restore -o "$NUPKG_DIR" -warnaserror)
if [[ -n "$release_version" ]]; then
  pack_args+=("-p:VersionPrefix=$release_version")
fi
dotnet pack "${pack_args[@]}" | tee "$pack_log"

if grep -Fq "is missing a readme" "$pack_log"; then
  printf 'ERROR: dotnet pack reported one or more packages missing a readme.\n' >&2
  exit 1
fi

package_paths=()
for pkg in "${EXPECTED_PACKAGES[@]}"; do
  if [[ -n "$release_version" ]]; then
    pkg_glob="${pkg}.${release_version}.nupkg"
  else
    pkg_glob="${pkg}.[0-9]*.nupkg"
  fi
  mapfile -t matches < <(find "$NUPKG_DIR" -maxdepth 1 -type f -name "$pkg_glob" | LC_ALL=C sort)
  if (( ${#matches[@]} != 1 )); then
    printf 'ERROR: Expected exactly 1 package matching %s, found %d.\n' "$pkg_glob" "${#matches[@]}" >&2
    ls -la "$NUPKG_DIR" >&2 || true
    exit 1
  fi
  package_paths+=("${pkg}=${matches[0]}")
done

python3 - "${package_paths[@]}" <<'PY'
import sys
import zipfile

for arg in sys.argv[1:]:
    pkg_id, pkg_path = arg.split("=", 1)
    with zipfile.ZipFile(pkg_path, "r") as zf:
        names = set(zf.namelist())

    if "README.md" not in names:
        sys.stderr.write(f"ERROR: {pkg_path} is missing required entry: README.md\n")
        sys.exit(1)

    if pkg_id == "Kern.Generators":
        required = ["analyzers/dotnet/cs/Kern.Generators.dll"]
    elif pkg_id == "Kern.Cli":
        required = []
    else:
        required = [f"lib/net11.0/{pkg_id}.dll", f"lib/net11.0/{pkg_id}.xml"]

    for entry in required:
        if entry not in names:
            sys.stderr.write(f"ERROR: {pkg_path} is missing required entry: {entry}\n")
            sys.exit(1)

    print(f"    OK: {pkg_id} contains README.md" + (f" and {', '.join(required)}" if required else ""))
PY

printf '    OK: verified %d .nupkg files.\n' "${#EXPECTED_PACKAGES[@]}"

printf '==> [3/5] Scaffolding starter templates and presets into temp directory...\n'
declare -a SMOKE_APPS=(
  "SmokeSsrApp:ssr:"
  "SmokeInertiaApp:inertia:"
  "SmokePresetSsrApp:ssr:--with-postgres --with-auth --with-jobs --with-realtime --with-ai"
  "SmokePresetInertiaApp:inertia:--with-postgres --with-auth --with-jobs --with-realtime --with-ai"
)

for entry in "${SMOKE_APPS[@]}"; do
  IFS=':' read -r app_name template preset_flags <<< "$entry"
  app_dir="$WORK_DIR/$app_name"
  flag_args=()
  if [[ -n "$preset_flags" ]]; then
    read -r -a flag_args <<< "$preset_flags"
  fi
  dotnet run --project src/Kern.Cli --no-build -c "$CONFIGURATION" -- \
    new "$app_name" --template "$template" "${flag_args[@]}" -o "$app_dir" > /dev/null
  printf '    OK: scaffolded %s (%s%s).\n' "$app_name" "$template" "${preset_flags:+ $preset_flags}"
done

preset_ssr_dir="$WORK_DIR/SmokePresetSsrApp"
for make_cmd in \
  "make:handler:Orders" \
  "make:job:SendWelcome" \
  "make:workflow:OrderApproval" \
  "make:package:Billing"; do
  # Split on last colon since subcommand itself contains ':'.
  kind="${make_cmd%:*}"
  name="${make_cmd##*:}"
  dotnet run --project src/Kern.Cli --no-build -c "$CONFIGURATION" -- \
    "$kind" "$name" -o "$preset_ssr_dir" > /dev/null
  printf '    OK: ran %s %s in SmokePresetSsrApp.\n' "$kind" "$name"
done

printf '==> [4/5] Writing isolated NuGet.Config pointing at local pack feed...\n'
cat > "$WORK_DIR/NuGet.Config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local-kern" value="$NUPKG_DIR" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
EOF
printf '    OK: wrote %s/NuGet.Config.\n' "$WORK_DIR"

printf '==> [5/5] Restoring, building, and smoke-testing scaffolded apps...\n'
for entry in "${SMOKE_APPS[@]}"; do
  IFS=':' read -r app_name template preset_flags <<< "$entry"
  app_dir="$WORK_DIR/$app_name"

  printf '    -> %s (%s): restore\n' "$app_name" "$template"
  dotnet restore "$app_dir/$app_name.slnx" --configfile "$WORK_DIR/NuGet.Config"

  printf '    -> %s (%s): build (-warnaserror)\n' "$app_name" "$template"
  dotnet build "$app_dir/$app_name.slnx" --no-restore -warnaserror

  printf '    -> %s (%s): list\n' "$app_name" "$template"
  list_output="$(dotnet run --project "$app_dir/$app_name.csproj" --no-build -- list)"
  expected_cmds=(route:list serve)
  if [[ -n "$preset_flags" ]]; then
    expected_cmds+=(queue:status auth:sessions ai:agents)
  fi
  for expected in "${expected_cmds[@]}"; do
    if ! printf '%s\n' "$list_output" | grep -Fq "$expected"; then
      printf 'ERROR: %s list output did not contain "%s".\n' "$app_name" "$expected" >&2
      printf '%s\n' "$list_output" >&2
      exit 1
    fi
  done

  printf '    -> %s (%s): route:list\n' "$app_name" "$template"
  route_output="$(dotnet run --project "$app_dir/$app_name.csproj" --no-build -- route:list)"
  if ! printf '%s\n' "$route_output" | grep -Eq '(^|[[:space:]])/([[:space:]]|$)'; then
    printf 'ERROR: %s route:list output did not contain route "/".\n' "$app_name" >&2
    printf '%s\n' "$route_output" >&2
    exit 1
  fi
  if ! printf '%s\n' "$route_output" | grep -Fq "/api/ping"; then
    printf 'ERROR: %s route:list output did not contain route "/api/ping".\n' "$app_name" >&2
    printf '%s\n' "$route_output" >&2
    exit 1
  fi
  if [[ -n "$preset_flags" ]] && ! printf '%s\n' "$route_output" | grep -Fq "/api/auth/me"; then
    printf 'ERROR: %s route:list output did not contain route "/api/auth/me".\n' "$app_name" >&2
    printf '%s\n' "$route_output" >&2
    exit 1
  fi

  printf '    OK: %s passed restore, build, list, and route:list.\n' "$app_name"
done

printf '\nRelease dry-run passed: changelog OK, %d packages packed and verified, %d starter/preset apps built and smoke-tested.\n' \
  "${#EXPECTED_PACKAGES[@]}" "${#SMOKE_APPS[@]}"
