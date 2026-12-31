using Kern.Core.Settings;
using Kern.Data.Settings;

namespace Kern.Tests;

internal static class UpgradeCompatibilitySettingsChecks
{
    private const string _key = "upgrade.site_name";

    public static async Task SeedAsync(
        string connectionString,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        await using PostgresSettingStore store = new(connectionString, timeProvider, useClientClock: true);
        await store.EnsureSchemaAsync(cancellationToken);
        SettingWriteResult result = await store.SetAsync(
            _key,
            SettingScope.Global,
            string.Empty,
            "\"Before Upgrade\"",
            isEncrypted: false,
            expectedVersion: 0,
            updatedByHash: null,
            cancellationToken);
        Assert.True(result.Succeeded);
    }

    public static async Task VerifyAsync(
        string connectionString,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        await using PostgresSettingStore store = new(connectionString, timeProvider, useClientClock: true);
        await store.EnsureSchemaAsync(cancellationToken);

        SettingRecord? loaded = await store.GetAsync(_key, SettingScope.Global, string.Empty, cancellationToken);
        Assert.NotNull(loaded);
        Assert.Equal("\"Before Upgrade\"", loaded.ValueJson);
        Assert.Equal(1, loaded.Version);
    }
}
