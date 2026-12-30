# Post-Release DX, Scaffolding & Packaging Fixes

- Updated `kern verify` (`VerifyCliCommand`) to detect when `Kern.Verify` is not registered in the target application and emit actionable setup instructions (including `--static-only`) in both console and `--json` output.
- Added `Properties/launchSettings.json` (`ASPNETCORE_ENVIRONMENT=Development`) to both `ssr` and `inertia` starter templates and removed `<ProjectReference>`-only attributes from `Kern.Generators` `<PackageReference>` in the `inertia` template.
- Added a parameterless `KernAIPackage()` constructor for consistency with all other `Kern*Package` types.
- Updated `docs/kern/getting-started.md`, `docs/kern/cli.md`, and `docs/kern/generators.md` with `dotnet tool install --global Kern.Cli` and NuGet `<PackageReference>` setup instructions.
- Updated `.github/workflows/release.yml` and `scripts/release-dry-run.sh` to pack and verify all 14 `Kern.*` packages including `Kern.Mail`.
