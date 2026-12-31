# Feature Flags

Kern provides multi-node feature flags built directly on official **`Microsoft.FeatureManagement`** (`IFeatureManager`, `IVariantFeatureManager`, `IFeatureDefinitionProvider`, `TargetingFilter`, `PercentageFilter`), read-through cached via **`HybridCache`**, and persisted in PostgreSQL (`kern_feature_flags`) with an in-memory fake for tests and local development.

- **Core API, provider, fake, validation & CLI (`Kern.Core.Features`):** `IFeatureFlagStore`, `InMemoryFeatureFlagStore`, `FeatureFlagDefinition`, `KernFeatureFlagsOptions`, `KernFeatureDefinitionProvider`, `KernTargetingContextAccessor`, `.RequireFeature(...)`, `KernFeatureFlagsStartupValidator`, and `feature:list` / `feature:enable` / `feature:disable` commands.
- **PostgreSQL store & package (`Kern.Data.Features`):** `KernFeatureFlagsPackage`, `AddKernFeatureFlags`, `KernFeatureFlagsValidator`, `PostgresFeatureFlagStore`, and `PostgresFeatureFlagSchema` (`kern_feature_flags`, advisory lock `739182660`, lock-free `to_regclass` fast-path).
- **Inertia helper (`Kern.Inertia`):** `InertiaFeatures.GetEnabledAsync`, `InertiaFeatures.GetStatesAsync`, and `registrar.ShareFeatureFlags()`.

## Package & Wiring in `Bootstrap/AppOptions.cs`

Declare every valid flag explicitly inside `Bootstrap/AppOptions.cs` so startup validation, CLI commands, and endpoint metadata reject unknown or misspelled flag names loudly (Rules 10 & 11):

```csharp
using Kern.Core;
using Kern.Data.Features;
using Kern.Inertia;

string? databaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");

KernOptions options = new()
{
    AppName = "MyApp",
    Packages =
    {
        new KernFeatureFlagsPackage(features =>
        {
            if (!string.IsNullOrWhiteSpace(databaseUrl))
            {
                features.PostgresConnectionString = databaseUrl;
            }

            features.CacheTtl = TimeSpan.FromSeconds(30);
            features.DeclareFlag(
                "tasks.beta-banner",
                description: "Shows the beta rollout badge on the home page.",
                defaultEnabled: true);
            features.DeclareFlag(
                "api.experimental-status",
                description: "Enables the experimental status endpoint.",
                defaultEnabled: false);
        }),
        new KernInertiaPackage(),
    },
    Register = static registrar => registrar.ShareFeatureFlags(),
};
```

When `PostgresConnectionString` is omitted, `InMemoryFeatureFlagStore` is registered for zero-config local development and tests.

## Evaluating Flags

Inject `Microsoft.FeatureManagement.IFeatureManager` (or `IVariantFeatureManager`) directly — Kern does not wrap it:

```csharp
if (await featureManager.IsEnabledAsync("tasks.beta-banner"))
{
    // Enabled for the current request user/role/percentage.
}
```

When evaluating outside an HTTP request (for example, background jobs or tests), pass an explicit `TargetingContext`:

```csharp
bool enabled = await featureManager.IsEnabledAsync(
    "tasks.beta-banner",
    new TargetingContext { UserId = userId, Groups = roles });
```

### Filter Semantics

- **Disabled (`Enabled = false`):** Always returns `false`.
- **User / role targeting (`AllowedUsers` or `AllowedRoles` non-empty):** Evaluates via `Microsoft.FeatureManagement`'s `TargetingFilter` (`UserId` comes from `ClaimTypes.NameIdentifier`, never email; `Groups` comes from `ClaimTypes.Role`). `DefaultRolloutPercentage` uses the flag's `Percentage` (`0–100`).
- **Pure percentage rollout (`AllowedUsers` and `AllowedRoles` empty, `1..99`):** Evaluates via `PercentageFilter`.
- **Always on (`Enabled = true`, `Percentage = 100`, no targeting lists):** Evaluates via `AlwaysOn`.

## Gating Endpoints

Use `.RequireFeature(name)` on Minimal API endpoints or groups:

```csharp
routes.MapGet("/api/features/status", static () => TypedResults.Ok(new { enabled = true }))
    .RequireFeature("api.experimental-status");
```

- Returns HTTP `404 Not Found` when disabled.
- Fails startup validation with `KernStartupException` if the flag name is invalid, undeclared, or feature flags are not registered.

## Inertia Shared Props

Use `registrar.ShareFeatureFlags()` (default prop name `"features"`) to expose the sorted list of enabled declared flags to every Inertia page, or call `InertiaFeatures.GetStatesAsync(httpContext, ct)` for a full flag-to-boolean map.

```csharp
[KernProps]
public sealed record FeatureFlagsSharedProps(IReadOnlyList<string> Features);
```

## Multi-Node Caching & Telemetry

- `KernFeatureDefinitionProvider` caches JSON-serializable `FeatureFlagDefinition` entries in `HybridCache` with tag `"kern:features"` and TTL `CacheTtl` (default 30s).
- CLI updates (`feature:enable`, `feature:disable`) invalidate the local `HybridCache` entry immediately; other nodes pick up updates automatically when `CacheTtl` expires (or when invalidated explicitly).
- Telemetry emits `KernDiagnostics.FeaturesSource` (`"Kern.Features"`) and counter `kern.features.evaluations` tagged only with declared `kern.feature.name` (or `"undeclared"`) and `kern.feature.outcome` (`"enabled"`, `"disabled"`, `"undeclared"`). User IDs, emails, and roles are never logged or tagged (Rule 14).

## CLI Commands

```bash
# List declared flags, rollout percentages, roles, and targeted user counts
kern feature:list

# Enable a flag globally (100% rollout)
kern feature:enable tasks.beta-banner

# Enable for specific roles, users, and/or percentage rollout
kern feature:enable api.experimental-status --percentage 25 --role Beta --user user-42

# Disable a flag (preserves stored targeting rules)
kern feature:disable api.experimental-status
```

All commands reject undeclared flags, invalid percentages, missing option values, duplicate `--percentage`, extra arguments, and unknown options (Rule 11). `feature:list` and `feature:enable` never echo raw user identifiers (Rule 14).

## Related Guides

- [Cache](./cache.md)
- [Inertia](./inertia.md)
- [Upgrading](./upgrading.md)
