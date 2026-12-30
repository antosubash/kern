# Migrate Solution Format to `.slnx`

- Replaced the legacy `Kern.sln` file with the modern XML `Kern.slnx` solution format containing all 7 projects (`/src/`, `/samples/`, `/tests/`), including `src/Kern.Data/Kern.Data.csproj` which was previously only referenced transitively.
- Updated `.editorconfig`, `.github/workflows/ci.yml`, and `tests/Kern.Tests/SourceGeneratorTests.cs` to reference `Kern.slnx`.
