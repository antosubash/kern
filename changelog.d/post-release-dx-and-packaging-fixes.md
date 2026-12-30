# Post-Release DX, Scaffolding & Packaging Fixes

- Included `Kern.Verify` and registered `KernVerifyPackage` by default in both `ssr` and `inertia` `kern new` starter templates so `kern verify` works out of the box on all newly scaffolded projects.
- Updated `kern verify` (`VerifyCliCommand` + `VerifyInstaller`) to automatically install `Kern.Verify` (matching the app's `Kern.Core` version), register `KernVerifyPackage` in `Bootstrap/AppOptions.cs`, rebuild, and run verification when invoked on existing applications that do not yet have `Kern.Verify` configured.
- Added `Properties/launchSettings.json` (`ASPNETCORE_ENVIRONMENT=Development`) to both `ssr` and `inertia` starter templates and removed `<ProjectReference>`-only attributes from `Kern.Generators` `<PackageReference>` in the `inertia` template.
- Added a parameterless `KernAIPackage()` constructor for consistency with all other `Kern*Package` types.
- Updated `docs/kern/getting-started.md`, `docs/kern/cli.md`, and `docs/kern/generators.md` with `dotnet tool install --global Kern.Cli`, default `Kern.Verify` scaffolding + auto-install behavior, and NuGet `<PackageReference>` setup instructions.
- Updated `.github/workflows/release.yml` and `scripts/release-dry-run.sh` to pack and verify all 14 `Kern.*` packages including `Kern.Mail`.
