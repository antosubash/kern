using Kern.Core.Maintenance;
using Kern.Data.Maintenance;

namespace Kern.Tests;

internal static class UpgradeCompatibilityMaintenanceChecks
{
    public static async Task SeedAsync(
        string connectionString,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        await using PostgresMaintenanceStore store = new(connectionString, timeProvider, useClientClock: true);
        await store.EnsureSchemaAsync(cancellationToken);
        string secretHash = KernMaintenanceValidation.ComputeSecretHash("upgrade-compat-bypass-secret-value");
        await store.EnableAsync(
            retryAfterSeconds: 90,
            message: "Upgrade compatibility maintenance check",
            bypassSecretHash: secretHash,
            pauseQueueWorkers: true,
            cancellationToken: cancellationToken);
    }

    public static async Task VerifyAsync(
        string connectionString,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        await using PostgresMaintenanceStore store = new(connectionString, timeProvider, useClientClock: true);
        await store.EnsureSchemaAsync(cancellationToken);

        MaintenanceState loaded = await store.GetStateAsync(cancellationToken);
        Assert.True(loaded.IsEnabled);
        Assert.Equal(90, loaded.RetryAfterSeconds);
        Assert.Equal("Upgrade compatibility maintenance check", loaded.Message);
        Assert.True(loaded.PauseQueueWorkers);
        Assert.NotNull(loaded.BypassSecretHash);
        Assert.True(KernMaintenanceValidation.VerifySecret("upgrade-compat-bypass-secret-value", loaded.BypassSecretHash));
    }
}
