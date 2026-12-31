using Kern.Core.Audit;
using Kern.Data.Audit;

namespace Kern.Tests;

internal static class UpgradeCompatibilityAuditChecks
{
    private const string _action = "upgrade.audit.probe";

    public static async Task SeedAsync(
        string connectionString,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        await using PostgresAuditStore store = new(
            connectionString,
            ensureSchemaOnStart: true,
            useClientClock: true,
            timeProvider: timeProvider);
        await store.EnsureSchemaAsync(cancellationToken);

        KernAuditLog log = new(store, new KernAuditOptions(), timeProvider);
        _ = await log.RecordAsync(
            new AuditEventInput
            {
                Action = _action,
                ActorType = AuditActorType.System,
                ActorId = "upgrade-probe",
                ResourceType = "upgrade",
                ResourceKey = "v1",
                Outcome = AuditOutcome.Success,
                Metadata = new Dictionary<string, string> { ["stage"] = "pre-upgrade" },
            },
            cancellationToken);
    }

    public static async Task VerifyAsync(
        string connectionString,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        await using PostgresAuditStore store = new(
            connectionString,
            ensureSchemaOnStart: true,
            useClientClock: true,
            timeProvider: timeProvider);
        await store.EnsureSchemaAsync(cancellationToken);

        IReadOnlyList<AuditEvent> events = await store.QueryAsync(
            new AuditQuery { Action = _action, Limit = 10 },
            cancellationToken);

        AuditEvent recorded = Assert.Single(events);
        Assert.Equal("upgrade", recorded.ResourceType);
        Assert.Equal("v1", recorded.ResourceKey);
        Assert.Equal("pre-upgrade", recorded.Metadata["stage"]);
    }
}
