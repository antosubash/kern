# Skip Full CI on Documentation-Only Changes

- Added `.github/scripts/changed-areas.sh` to classify changes as doc-only (root `*.md`, `docs/**`, `changelog.d/**`) versus code/CI/tooling changes. Empty diffs fail safe to `code=true`.
- Updated `.github/workflows/ci.yml` with a lightweight `changes` job, gated `verify` (`Build, lint, test, and pack`) on `needs.changes.outputs.code == 'true'`, and added an `All checks` aggregator job.
