using Kern.Data.Testing;
using Kern.Jobs.Scheduling;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class ScheduleStoreContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task InMemoryScheduleStore_SatisfiesSharedContract()
    {
        FakeTimeProvider timeProvider = new(_fixedNow);
        InMemoryScheduleStore store = new(timeProvider);

        await RunContractSuiteAsync(store, timeProvider, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PostgresScheduleStore_SatisfiesSharedContract()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        FakeTimeProvider timeProvider = new(_fixedNow);
        await using PostgresScheduleStore store = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true);

        await RunContractSuiteAsync(store, timeProvider, cancellationToken);
    }

    [Fact]
    public async Task PostgresScheduleStore_ConcurrentMultiNodeClaims_ClaimEachSlotExactlyOnce()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        FakeTimeProvider timeProvider = new(_fixedNow);
        ScheduleDefinition definition = new("cluster.heartbeat", "*/5 * * * *", "UTC", "jobs.heartbeat", "default");
        DateTimeOffset? ComputeNext(string _, DateTimeOffset now) => now.AddMinutes(5);

        const int nodeCount = 8;
        PostgresScheduleStore[] nodes = new PostgresScheduleStore[nodeCount];
        try
        {
            for (int i = 0; i < nodeCount; i++)
            {
                nodes[i] = new PostgresScheduleStore(database.ConnectionString, timeProvider, useClientClock: true);
            }

            await nodes[0].EnsureSchemaAsync(cancellationToken);
            await nodes[0].SyncSchedulesAsync([definition], ComputeNext, cancellationToken);

            // Advance past the first 5-minute slot so all 8 nodes race for the exact same slot.
            timeProvider.Advance(TimeSpan.FromMinutes(5));

            Task<IReadOnlyList<ClaimedScheduleSlot>>[] claimTasks = new Task<IReadOnlyList<ClaimedScheduleSlot>>[nodeCount];
            for (int i = 0; i < nodeCount; i++)
            {
                PostgresScheduleStore node = nodes[i];
                claimTasks[i] = Task.Run(
                    () => node.ClaimDueAsync([definition.Name], maxBatchSize: 8, ComputeNext, cancellationToken),
                    cancellationToken);
            }

            IReadOnlyList<ClaimedScheduleSlot>[] results = await Task.WhenAll(claimTasks);
            int totalClaimed = results.Sum(static batch => batch.Count);

            Assert.Equal(1, totalClaimed);

            ScheduleState? state = await nodes[0].GetAsync(definition.Name, cancellationToken);
            Assert.NotNull(state);
            Assert.Equal(_fixedNow.AddMinutes(5), state.LastRunAt);
            Assert.Equal(_fixedNow.AddMinutes(10), state.NextRunAt);
        }
        finally
        {
            foreach (PostgresScheduleStore? node in nodes)
            {
                if (node is not null)
                {
                    await node.DisposeAsync();
                }
            }
        }
    }

    private static async Task RunContractSuiteAsync(
        IScheduleStore store,
        FakeTimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        // EnsureSchemaAsync must be idempotent.
        await store.EnsureSchemaAsync(cancellationToken);
        await store.EnsureSchemaAsync(cancellationToken);

        ScheduleDefinition alpha = new("alpha.cleanup", "*/5 * * * *", "UTC", "jobs.cleanup", "default");
        ScheduleDefinition beta = new("beta.report", "0 * * * *", "UTC", "jobs.report", "reports");

        DateTimeOffset? ComputeInitial(string name, DateTimeOffset now) =>
            string.Equals(name, alpha.Name, StringComparison.Ordinal)
                ? now.AddMinutes(5)
                : now.AddHours(1);

        await store.SyncSchedulesAsync([beta, alpha], ComputeInitial, cancellationToken);

        IReadOnlyList<ScheduleState> listed = await store.ListAsync(cancellationToken);
        Assert.Equal(2, listed.Count);
        Assert.Equal(alpha.Name, listed[0].Name);
        Assert.Equal(beta.Name, listed[1].Name);
        Assert.Equal(_fixedNow.AddMinutes(5), listed[0].NextRunAt);
        Assert.Null(listed[0].LastRunAt);
        Assert.Null(listed[0].LastEnqueuedJobId);

        Assert.Null(await store.GetAsync("unknown.schedule", cancellationToken));

        // Before due time, nothing is claimed.
        IReadOnlyList<ClaimedScheduleSlot> tooEarly = await store.ClaimDueAsync(
            [alpha.Name, beta.Name],
            maxBatchSize: 10,
            ComputeInitial,
            cancellationToken);
        Assert.Empty(tooEarly);

        // Unchanged cron/timezone sync preserves existing NextRunAt watermark.
        timeProvider.Advance(TimeSpan.FromMinutes(2));
        ScheduleDefinition alphaUpdatedQueue = alpha with { Queue = "maintenance" };
        await store.SyncSchedulesAsync([alphaUpdatedQueue], ComputeInitial, cancellationToken);

        ScheduleState? preserved = await store.GetAsync(alpha.Name, cancellationToken);
        Assert.NotNull(preserved);
        Assert.Equal("maintenance", preserved.Queue);
        Assert.Equal(_fixedNow.AddMinutes(5), preserved.NextRunAt);

        // Advance to the due slot; claim returns alpha only, advances watermark, and second claim is empty.
        timeProvider.Advance(TimeSpan.FromMinutes(3));
        IReadOnlyList<ClaimedScheduleSlot> claimed = await store.ClaimDueAsync(
            [alpha.Name, beta.Name],
            maxBatchSize: 10,
            ComputeInitial,
            cancellationToken);

        ClaimedScheduleSlot slot = Assert.Single(claimed);
        Assert.Equal(alpha.Name, slot.Name);
        Assert.Equal(_fixedNow.AddMinutes(5), slot.ScheduledFor);
        Assert.Equal(_fixedNow.AddMinutes(10), slot.NextRunAt);

        IReadOnlyList<ClaimedScheduleSlot> secondClaim = await store.ClaimDueAsync(
            [alpha.Name, beta.Name],
            maxBatchSize: 10,
            ComputeInitial,
            cancellationToken);
        Assert.Empty(secondClaim);

        // RecordRunAsync persists job ID and keeps LastRunAt monotonic.
        await store.RecordRunAsync(alpha.Name, slot.ScheduledFor, jobId: 42, cancellationToken);
        ScheduleState? afterRecord = await store.GetAsync(alpha.Name, cancellationToken);
        Assert.NotNull(afterRecord);
        Assert.Equal(42, afterRecord.LastEnqueuedJobId);
        Assert.Equal(_fixedNow.AddMinutes(5), afterRecord.LastRunAt);

        // Changing cron expression recomputes NextRunAt while preserving LastRunAt.
        ScheduleDefinition alphaNewCron = alphaUpdatedQueue with { CronExpression = "*/15 * * * *" };
        await store.SyncSchedulesAsync(
            [alphaNewCron],
            (_, now) => now.AddMinutes(15),
            cancellationToken);

        ScheduleState? afterCronChange = await store.GetAsync(alpha.Name, cancellationToken);
        Assert.NotNull(afterCronChange);
        Assert.Equal("*/15 * * * *", afterCronChange.CronExpression);
        Assert.Equal(_fixedNow.AddMinutes(20), afterCronChange.NextRunAt);
        Assert.Equal(_fixedNow.AddMinutes(5), afterCronChange.LastRunAt);

        // ClaimDueAsync ignores schedules not in the requested registered name filter.
        timeProvider.Advance(TimeSpan.FromHours(1));
        IReadOnlyList<ClaimedScheduleSlot> filteredClaim = await store.ClaimDueAsync(
            [alpha.Name],
            maxBatchSize: 10,
            (_, now) => now.AddMinutes(15),
            cancellationToken);
        Assert.Single(filteredClaim, item => item.Name == alpha.Name);

        // beta is still due when included in the filter.
        IReadOnlyList<ClaimedScheduleSlot> betaClaim = await store.ClaimDueAsync(
            [beta.Name],
            maxBatchSize: 1,
            (_, now) => now.AddHours(1),
            cancellationToken);
        Assert.Single(betaClaim, item => item.Name == beta.Name);
    }

    private static string GetAdminConnectionString() =>
        Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL") ?? _defaultPostgresConnectionString;
}
