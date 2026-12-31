using Kern.Core.Audit;
using Kern.Data.Audit;
using Kern.Data.Testing;

namespace Kern.Tests;

public sealed class AuditBenchmarkTests
{
    [Fact]
    public async Task AuditRecord_InMemoryVsPostgres()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (int warmup, int iterations) = HotPathBenchmarkMetrics.GetCounts();

        InMemoryAuditStore inMemory = new(TimeProvider.System);
        await RunBenchAsync("InMemory", inMemory, warmup, iterations, ct);

        string? pgAdminUrl = HotPathBenchmarkMetrics.GetPostgresConnectionString();
        if (pgAdminUrl is not null)
        {
            await using KernPostgresTestDatabase database = await HotPathBenchmarkMetrics.CreatePostgresDatabaseAsync(pgAdminUrl, ct);
            await using PostgresAuditStore postgres = new(database.ConnectionString, ensureSchemaOnStart: true, useClientClock: false);
            await RunBenchAsync("PostgreSQL", postgres, warmup, iterations, ct);
        }
        else
        {
            HotPathBenchmarkMetrics.WriteSkip("Audit Record [PostgreSQL]", HotPathBenchmarkMetrics.PostgresUrlEnvVar);
        }
    }

    private static async Task RunBenchAsync(
        string driverLabel,
        IAuditStore store,
        int warmup,
        int iterations,
        CancellationToken ct)
    {
        await store.EnsureSchemaAsync(ct);
        KernAuditLog log = new(store, new KernAuditOptions(), TimeProvider.System);
        AuditEventInput input = new()
        {
            Action = "task.created",
            ActorType = AuditActorType.User,
            ActorId = "bench-user-1",
            ResourceType = "task",
            ResourceId = "42",
            Outcome = AuditOutcome.Success,
            Metadata = new Dictionary<string, string> { ["done"] = "false" },
        };

        HotPathBenchmarkMetrics.BenchmarkResult result = await HotPathBenchmarkMetrics.MeasureAsync(
            $"Audit Record [{driverLabel}]",
            warmup,
            iterations,
            async _ =>
            {
                AuditEvent evt = await log.RecordAsync(input, ct);
                Assert.True(evt.Id > 0);
            });

        HotPathBenchmarkMetrics.WriteResult(result);
    }
}
