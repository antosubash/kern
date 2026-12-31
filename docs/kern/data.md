# PostgreSQL Data Layer

`Kern.Data` integrates Entity Framework Core 11 and `Npgsql.EntityFrameworkCore.PostgreSQL` directly without wrapping EF Core's query or change-tracking APIs. Consistent with Kern's single-database principle (Rule 4), PostgreSQL is the sole supported database.

## Packages

Versions are managed centrally in `Directory.Packages.props`:

- `Microsoft.EntityFrameworkCore` (`11.0.1`)
- `Npgsql.EntityFrameworkCore.PostgreSQL` (`11.0.0`)

`Kern.Data` also references `Kern.Core` and `Microsoft.AspNetCore.App`. Applications generating EF Core migrations add `Microsoft.EntityFrameworkCore.Design` (`PrivateAssets="all"`).

## Setup

Register your `DbContext` in `Bootstrap/AppOptions.cs` with `KernPostgresPackage<TContext>` (recommended when using `options.Packages`):

```csharp
using Kern.Core;
using Kern.Data;

string? rawDatabaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");
string? databaseUrl = string.IsNullOrWhiteSpace(rawDatabaseUrl) ? null : rawDatabaseUrl;

KernOptions options = new();

if (databaseUrl is not null)
{
    options.Packages.Add(new KernPostgresPackage<AppDbContext>(postgres =>
    {
        postgres.ConnectionString = databaseUrl;
        postgres.MaxRetryCount = 3;
        postgres.CommandTimeoutSeconds = 30;
    }));
}
```

`KernPostgresPackage<TContext>` validates `KernPostgresOptions` via `KernPostgresValidator.CollectErrors` inside `OnAfterRegister` (aggregating any problems into `KernStartupException`), calls `services.AddKernPostgres<TContext>(...)`, and automatically registers `db:migrate` (`DbMigrateCommand<TContext>`) and `db:status` (`DbStatusCommand<TContext>`).

**Normalizing `DATABASE_URL`:** When mixing `Kern.Data` with optional-Postgres subsystems (`Kern.Cache`, `Kern.RateLimiting`, `Kern.AI`, `Kern.Auth`, `Kern.Jobs`, `Kern.Realtime`), normalize whitespace-only values to `null` as shown above. `Kern.Auth`, `Kern.AI`, `Kern.Jobs`, and `Kern.Realtime` branch on `PostgresConnectionString is not null`, and all subsystem validators reject empty or whitespace-only strings — passing `""` or `"   "` fails startup instead of falling back to in-memory stores.

For manual wiring without `options.Packages`, call `AddKernPostgres<TContext>` inside `ConfigureServices` and `AddKernDatabaseCommands<TContext>` on `KernOptions`:

```csharp
using Kern.Core;
using Kern.Data;

string connectionString = Environment.GetEnvironmentVariable("DATABASE_URL") ?? string.Empty;

KernOptions options = new()
{
    ConfigureServices = services =>
    {
        services.AddKernPostgres<AppDbContext>(postgres =>
        {
            postgres.ConnectionString = connectionString;
            postgres.MaxRetryCount = 3;
            postgres.CommandTimeoutSeconds = 30;
        });
    },
};

options.AddKernDatabaseCommands<AppDbContext>();
```

`AddKernPostgres<TContext>` validates options immediately via `KernPostgresValidator.Validate`, registers `TContext` with `services.AddDbContext<TContext>(...)` and `UseNpgsql`, and registers a `"postgres"` health check wired into `KernOptions.HealthPath` (`"/up"` by default).

- `npgsql.EnableRetryOnFailure(options.MaxRetryCount)` is enabled when `MaxRetryCount > 0`.
- `npgsql.CommandTimeout(options.CommandTimeoutSeconds.Value)` is applied when `CommandTimeoutSeconds.HasValue`.
- `dbOptions.EnableDetailedErrors()` and `dbOptions.EnableSensitiveDataLogging()` are enabled only when explicitly opted into.

### Authoring EF Core Migrations

Add `Microsoft.EntityFrameworkCore.Design` (`PrivateAssets="all"`), provide an `IDesignTimeDbContextFactory<TContext>`, and generate migrations with `dotnet ef migrations add <Name>`:

```bash
dotnet ef migrations add InitialTasks --project src/MyApp --output-dir Data/Migrations
```

EF Core discovers migrations using `[DbContext(typeof(TContext))]` and `[Migration("<id>")]` (placed on the generated `*.Designer.cs` partial class). If you author a `Migration` class manually without `dotnet ef`, apply both attributes directly to the class so `db:status` and `db:migrate` discover it.

## `KernPostgresOptions`

| Property | Type | Default | Description |
| --- | --- | --- | --- |
| `ConnectionString` | `string` | `string.Empty` | Npgsql PostgreSQL connection string. Must specify both `Host` and `Database`. |
| `EnableDetailedErrors` | `bool` | `false` | Enables EF Core detailed query errors. Keep `false` in production. |
| `EnableSensitiveDataLogging` | `bool` | `false` | Enables EF Core parameter value logging. Keep `false` outside local debugging to avoid leaking secrets or personal data (Rule 14). |
| `CommandTimeoutSeconds` | `int?` | `null` | Optional per-command timeout in seconds. When set, must be greater than `0`. |
| `MaxRetryCount` | `int` | `3` | Retry count passed to `EnableRetryOnFailure`. Must be `>= 0`; set to `0` to disable retries. |

## Fail-Fast Validation & Secret Safety

`KernPostgresValidator.Validate(KernPostgresOptions options)` checks every rule before throwing a single `InvalidOperationException` listing all configuration errors:

- `ConnectionString` must not be `null`, empty, or whitespace.
- `ConnectionString` must parse via `NpgsqlConnectionStringBuilder`.
- Parsed connection string must specify a non-blank `Host` and `Database`.
- `MaxRetryCount` must be greater than or equal to `0`.
- `CommandTimeoutSeconds`, when provided, must be greater than `0`.

To enforce secret safety (Rule 14), parser failures (`ArgumentException` / `FormatException`) from `NpgsqlConnectionStringBuilder` are caught and replaced with the static message `"ConnectionString is not a valid Npgsql connection string."`. Neither the raw connection string nor its password is ever echoed.

### Health Check Safety

`AddKernPostgres<TContext>` registers the internal `KernPostgresHealthCheck<TContext>` under the name `"postgres"`. Each probe creates an `AsyncServiceScope`, resolves `TContext`, and runs `db.Database.CanConnectAsync(cancellationToken)`:

- Returns `Healthy("PostgreSQL connection is healthy.")` when connectivity succeeds.
- Returns `Unhealthy("PostgreSQL connection failed.")` when `CanConnectAsync` returns `false`.
- Catches `NpgsqlException`, `InvalidOperationException`, and `TimeoutException` and returns `Unhealthy($"PostgreSQL connection failed ({ex.GetType().Name}).")`, never attaching exception instances or messages that could leak credentials or hosts.

## Database Commands (`Kern.Data.Commands`)

Calling `options.AddKernDatabaseCommands<TContext>()` registers two `IKernCommand` implementations on `KernOptions.Commands`:

| Command | Type | Description |
| --- | --- | --- |
| `db:migrate` | `DbMigrateCommand<TContext>` | Applies pending EF Core PostgreSQL migrations. Prints a green rounded `Panel` (`Database is up to date.`) when none are pending, or a rounded `Table` listing each applied migration. |
| `db:status` | `DbStatusCommand<TContext>` | Shows applied (`Applied`) and pending (`Pending`) EF Core PostgreSQL migrations in a rounded `Table`, or `No migrations found.` when both lists are empty. |

Both commands create an `AsyncServiceScope`, propagate `CancellationToken`, escape migration names with `Spectre.Console.Markup.Escape`, refuse unexpected arguments with exit code `1`, and return exit code `0` on success. `db:status` checks applied migrations once and computes pending migrations locally.

Run them through the application binary or `kern`:

```bash
dotnet run --project samples/Kern.Playground -- db:status
dotnet run --project samples/Kern.Playground -- db:migrate
```

## Isolated Test Databases (`Kern.Data.Testing`)

`KernPostgresTestDatabase` implements `IAsyncDisposable` to give each test process or scope its own PostgreSQL database so tests can run safely in parallel (Rule 21):

```csharp
using Kern.Data.Testing;
using Microsoft.EntityFrameworkCore;

await using KernPostgresTestDatabase testDb = await KernPostgresTestDatabase.CreateAsync(
    adminConnectionString,
    async (connectionString, ct) =>
    {
        DbContextOptions<AppDbContext> dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connectionString)
            .Options;

        await using AppDbContext db = new(dbOptions);
        await db.Database.MigrateAsync(ct);
    },
    cancellationToken);

// Use testDb.ConnectionString and testDb.DatabaseName in the test.
```

Safety guarantees enforced by `KernPostgresTestDatabase`:

- Validates `adminConnectionString` with `KernPostgresValidator.Validate` before connecting.
- Generates unique names formatted as `kern_test_{Guid.NewGuid():N}` and verifies them against `[GeneratedRegex("^kern_test_[0-9a-f]{32}$", RegexOptions.CultureInvariant)]` before both `CREATE DATABASE` and `DROP DATABASE` (since DDL identifiers cannot be parameterized).
- Sets `Pooling = false` on both the admin and test connection strings so connections close cleanly before teardown.
- Disposes (drops) the newly created database automatically if `migrateAsync` throws.
- `DisposeAsync()` is idempotent (`Interlocked.Exchange`), terminates active backends using a parameterized `pg_terminate_backend` query, and executes `DROP DATABASE IF EXISTS "{DatabaseName}" WITH (FORCE);`.

## Explicit Environment-Gated Database Seeders (`db:seed`)

Register idempotent `IKernSeeder` implementations explicitly via `KernSeedingPackage` or `KernPostgresOptions.AddSeeder<TSeeder>()` (no reflection scanning — Rule 10):

```csharp
options.Packages.Add(new KernSeedingPackage(static seeders =>
{
    seeders.AddSeeder<PlaygroundTaskSeeder>();
}));
```

Run seeders from the CLI or integration tests:

```bash
dotnet run -- db:seed --dry-run
dotnet run -- db:seed
dotnet run -- db:seed --seeder playground.tasks
kern make:seeder DemoTasks
```

- **Fail-closed Production guard (Rule 11):** In `Production`, `db:seed` refuses any seeder with `AllowInProduction == false` and refuses even `AllowInProduction == true` seeders unless `--allow-production` is explicitly passed.
- **Test reuse:** Call `await app.SeedAsync()` on `KernTestApp<TEntryPoint>` to run the same idempotent seeders inside isolated integration tests.
