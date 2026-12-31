using Kern.Core.Settings;

namespace Kern.Playground.Configuration;

/// <summary>
/// Compile-time strongly-typed Playground settings with zero hardcoded key strings.
/// <c>Kern.Generators</c> emits <c>AppSettings.All</c> and the TypeScript <c>AppSettingsPublic</c> interface.
/// </summary>
[KernSettings]
public static partial class AppSettings
{
    public static readonly GlobalSettingKey<string> SiteName = SettingKey.Global(
        defaultValue: "Kern Playground",
        isPublic: true,
        description: "Public application display name.",
        validate: static v => !string.IsNullOrWhiteSpace(v) && v.Length <= 80 ? null : "SiteName must be 1..80 characters.");

    public static readonly UserSettingKey<int> DefaultPageSize = SettingKey.UserOrGlobal(
        defaultValue: 20,
        isPublic: true,
        description: "Default pagination page size.",
        validate: static v => v is >= 5 and <= 100 ? null : "DefaultPageSize must be between 5 and 100.");

    public static readonly UserSettingKey<bool> CompactMode = SettingKey.UserOrGlobal(
        defaultValue: false,
        isPublic: true,
        description: "Compact task list layout preference.");

    public static readonly GlobalSecretSettingKey WebhookToken = SettingKey.GlobalSecret(
        description: "Optional outbound integration token (encrypted at rest).");
}
