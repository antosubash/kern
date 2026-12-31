using Kern.Core.Features;
using Kern.Data.Features;

namespace Kern.Tests;

internal static class UpgradeCompatibilityFeatureFlagChecks
{
    private const string _flagName = "upgrade.feature-flag";

    public static async Task SeedAsync(
        string connectionString,
        TimeProvider timeProvider,
        DateTimeOffset fixedNow,
        CancellationToken cancellationToken)
    {
        await using PostgresFeatureFlagStore store = new(connectionString, timeProvider, useClientClock: true);
        await store.EnsureSchemaAsync(cancellationToken);
        await store.SetAsync(
            new FeatureFlagDefinition(
                _flagName,
                Enabled: true,
                Percentage: 35,
                AllowedUsers: ["upgrade-user"],
                AllowedRoles: ["Admin"],
                Description: "Upgrade compatibility flag",
                UpdatedAt: fixedNow),
            cancellationToken);
    }

    public static async Task VerifyAsync(
        string connectionString,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        await using PostgresFeatureFlagStore store = new(connectionString, timeProvider, useClientClock: true);
        await store.EnsureSchemaAsync(cancellationToken);

        FeatureFlagDefinition? loaded = await store.GetAsync(_flagName, cancellationToken);
        Assert.NotNull(loaded);
        Assert.True(loaded.Enabled);
        Assert.Equal(35, loaded.Percentage);
        Assert.Equal(["upgrade-user"], loaded.AllowedUsers);
        Assert.Equal(["Admin"], loaded.AllowedRoles);
        Assert.Equal("Upgrade compatibility flag", loaded.Description);
    }
}
