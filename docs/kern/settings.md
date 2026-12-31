# Multi-Node Application & User Settings

Kern provides strongly-typed, multi-node runtime settings with layered resolution (`User` → `Global` → `Declared Default`), optimistic concurrency (`version` CAS), `IDataProtectionProvider`-encrypted secrets, and zero hardcoded strings in C# or TypeScript.

## Declare strongly-typed settings without hardcoded strings

Annotate a `static partial class` with `[KernSettings]` and declare keys with `SettingKey.Global<T>`, `SettingKey.UserOrGlobal<T>`, `SettingKey.GlobalSecret`, or `SettingKey.UserSecret`. Canonical storage keys are derived automatically from the C# member name (`[CallerMemberName]`):

```csharp
using Kern.Core.Settings;

namespace MyApp.Configuration;

[KernSettings]
public static partial class AppSettings
{
    public static readonly GlobalSettingKey<string> SiteName = SettingKey.Global(
        defaultValue: "My App",
        isPublic: true,
        description: "Public application display name.");

    public static readonly UserSettingKey<int> DefaultPageSize = SettingKey.UserOrGlobal(
        defaultValue: 20,
        isPublic: true,
        validate: static v => v is >= 5 and <= 100 ? null : "Must be between 5 and 100.");

    public static readonly GlobalSecretSettingKey WebhookToken = SettingKey.GlobalSecret(
        description: "Outbound integration token (encrypted at rest).");
}
```

- **Compile-time safety:** `GlobalSettingKey<T>` cannot be passed to `SetForUserAsync`, and `GlobalSecretSettingKey` / `UserSecretSettingKey` cannot be marked `isPublic: true`.
- **Source generation:** `Kern.Generators` emits `AppSettings.All` and a strict TypeScript interface (`AppSettingsPublic`) containing only `isPublic: true` non-secret settings (diagnostic `KERN004` on invalid declarations).

## Register in `Bootstrap/AppOptions.cs`

```csharp
options.Packages.Add(new KernSettingsPackage(settings =>
{
    settings.PostgresConnectionString = databaseConnectionString;
    settings.Register(AppSettings.All);
}));

options.Register = static registrar => registrar.SharePublicSettings();
```

## Read, write, and handle conflicts

```csharp
string siteName = await settings.GetAsync(AppSettings.SiteName, cancellationToken);
int pageSize = await settings.GetForUserAsync(AppSettings.DefaultPageSize, userId, cancellationToken);
SettingWriteResult result = await settings.SetGlobalAsync(
    AppSettings.DefaultPageSize,
    50,
    expectedVersion: 1,
    actorId: currentUserId,
    cancellationToken: cancellationToken);
string? secret = await settings.GetSecretAsync(AppSettings.WebhookToken, cancellationToken);
```

On concurrent edits (`result.Status == SettingWriteStatus.Conflict`), return `KernConflictProblem.Create(...)` (`409 Conflict` with `expectedVersion` and `actualVersion`).

## CLI commands

| Command | Purpose |
| --- | --- |
| `settings:list` | List declared settings and global overrides (secrets always masked as `********`) |
| `settings:get <key> [--user <userId>]` | Read the effective setting value (secrets masked) |
| `settings:set <key> (<value> \| --stdin) [--user <userId>]` | Write a declared setting (secret settings require `--stdin` to avoid leaking into shell history) |
| `settings:reset <key> [--user <userId>]` | Reset an override back to its inherited default |
