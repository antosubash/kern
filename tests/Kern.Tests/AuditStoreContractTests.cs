using Kern.Core.Audit;
using Kern.Data.Audit;
using Kern.Data.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class AuditStoreContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _memoryStore = "in-memory";
    private const string _postgresStore = "postgres";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(_memoryStore)]
    [InlineData(_postgresStore)]
    public async Task AppendQueryPruneAndStats_FollowSharedContract(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness? harness = await TryCreateStoreAsync(storeKind, ct);
        if (harness is null)
        {
            return;
        }

        IAuditStore store = harness.Store;
        Assert.Equal(storeKind, store.DriverName);
        await store.EnsureSchemaAsync(ct);

        KernAuditOptions options = new();
        KernAuditLog log = new(store, options, harness.TimeProvider);

        AuditEvent first = await log.RecordAsync(
            new AuditEventInput
            {
                Action = "task.created",
                ActorType = AuditActorType.User,
                ActorId = "user-1",
                ResourceType = "task",
                ResourceId = "100",
                Outcome = AuditOutcome.Success,
                Metadata = new Dictionary<string, string> { ["done"] = "false" },
            },
            ct);

        harness.TimeProvider.Advance(TimeSpan.FromHours(30));

        AuditEvent second = await log.RecordAsync(
            new AuditEventInput
            {
                Action = "task.deleted",
                ActorType = AuditActorType.ApiToken,
                ActorId = "token-9",
                ResourceType = "task",
                ResourceKey = "batch-1",
                Outcome = AuditOutcome.Denied,
            },
            ct);

        Assert.True(second.Id > first.Id);

        // Query returns newest first.
        IReadOnlyList<AuditEvent> all = await log.QueryAsync(cancellationToken: ct);
        Assert.Equal(2, all.Count);
        Assert.Equal("task.deleted", all[0].Action);
        Assert.Equal("task.created", all[1].Action);
        Assert.Equal("false", all[1].Metadata["done"]);

        // Filter by action and actor hash.
        IReadOnlyList<AuditEvent> filtered = await log.QueryAsync(
            new AuditQuery
            {
                Action = "task.created",
                ActorIdHash = first.ActorIdHash,
                Outcome = AuditOutcome.Success,
            },
            ct);
        Assert.Single(filtered);
        Assert.Equal(first.Id, filtered[0].Id);

        // Stats count 24h window accurately (only second is within last 24h).
        AuditStats stats = await log.GetStatsAsync(ct);
        Assert.Equal(2, stats.TotalCount);
        Assert.Equal(1, stats.Last24HoursCount);
        Assert.Equal(1, stats.DeniedLast24HoursCount);
        Assert.Equal(0, stats.FailureLast24HoursCount);

        // Prune events older than 24h removes first and keeps second.
        long pruned = await log.PruneAsync(TimeSpan.FromHours(24), ct);
        Assert.Equal(1, pruned);

        IReadOnlyList<AuditEvent> afterPrune = await log.QueryAsync(cancellationToken: ct);
        Assert.Single(afterPrune);
        Assert.Equal(second.Id, afterPrune[0].Id);

        // RecordBatchAsync persists all events atomically with strictly increasing IDs.
        IReadOnlyList<AuditEvent> batchEvents = await log.RecordBatchAsync(
            [
                new AuditEventInput
                {
                    Action = "batch.step",
                    ActorType = AuditActorType.Job,
                    ActorId = "worker-1",
                    ResourceType = "batch",
                    ResourceKey = "item-1",
                    Outcome = AuditOutcome.Success,
                },
                new AuditEventInput
                {
                    Action = "batch.step",
                    ActorType = AuditActorType.Job,
                    ActorId = "worker-1",
                    ResourceType = "batch",
                    ResourceKey = "item-2",
                    Outcome = AuditOutcome.Failure,
                    Metadata = new Dictionary<string, string> { ["attempt"] = "2" },
                },
            ],
            ct);

        Assert.Equal(2, batchEvents.Count);
        Assert.True(batchEvents[1].Id > batchEvents[0].Id);
        Assert.Equal("item-1", batchEvents[0].ResourceKey);
        Assert.Equal("item-2", batchEvents[1].ResourceKey);
        Assert.Equal("2", batchEvents[1].Metadata["attempt"]);
    }

    private static async Task<StoreHarness?> TryCreateStoreAsync(string storeKind, CancellationToken ct)
    {
        FakeTimeProvider time = new(_fixedNow);
        if (string.Equals(storeKind, _memoryStore, StringComparison.Ordinal))
        {
            return new StoreHarness(new InMemoryAuditStore(time), time, database: null, disposableStore: null);
        }

        string? adminConnection = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        if (string.IsNullOrWhiteSpace(adminConnection))
        {
            adminConnection = _defaultPostgresConnectionString;
        }

        KernPostgresTestDatabase db = await KernPostgresTestDatabase.CreateAsync(adminConnection, cancellationToken: ct);
        PostgresAuditStore pgStore = new(
            db.ConnectionString,
            ensureSchemaOnStart: true,
            useClientClock: true,
            timeProvider: time);
        return new StoreHarness(pgStore, time, db, pgStore);
    }

    private sealed class StoreHarness(
        IAuditStore store,
        FakeTimeProvider timeProvider,
        KernPostgresTestDatabase? database,
        IAsyncDisposable? disposableStore) : IAsyncDisposable
    {
        public IAuditStore Store { get; } = store;

        public FakeTimeProvider TimeProvider { get; } = timeProvider;

        public async ValueTask DisposeAsync()
        {
            if (disposableStore is not null)
            {
                await disposableStore.DisposeAsync();
            }

            if (database is not null)
            {
                await database.DisposeAsync();
            }
        }
    }
}
