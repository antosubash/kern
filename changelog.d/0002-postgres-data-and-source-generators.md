# PostgreSQL Data Layer & Compile-Time TypeScript Generator

- Added `Kern.Data` (`AddKernPostgres`, `AddKernDatabaseCommands`, `KernPostgresValidator`, `db:migrate`, `db:status`, and isolated `KernPostgresTestDatabase`) built directly on EF Core 11 and `Npgsql.EntityFrameworkCore.PostgreSQL` `11.0.0` with zero secret leakage in errors or health checks.
- Added `Kern.Generators` (`KernPropsTypeScriptGenerator` using Roslyn `IIncrementalGenerator`) and `[KernProps]` in `Kern.Inertia` to emit deterministic TypeScript `.d.ts` prop definitions at compile time and report `KERN001` for unsupported types.
- Updated `samples/Kern.Playground` with `ITaskRepository` (`InMemoryTaskRepository` default + `PostgresTaskRepository` / `PlaygroundDbContext` with EF Core migration when `DATABASE_URL` is configured), `types:generate` command, and generated TypeScript prop types imported by `Home.tsx` and `Tasks.tsx`.
- Added shared `TaskRepositoryContractTests`, `PostgresDataTests`, and `SourceGeneratorTests`, plus PostgreSQL 17 service container configuration in `.github/workflows/ci.yml`.
