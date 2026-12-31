using Kern.Data.Testing;
using Kern.Jobs.Batches;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class JobBatchStoreContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task InMemoryJobBatchStore_SatisfiesSharedContract()
    {
        FakeTimeProvider timeProvider = new(_fixedNow);
        InMemoryJobBatchStore store = new(timeProvider);

        await RunContractSuiteAsync(store, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PostgresJobBatchStore_SatisfiesSharedContract()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        FakeTimeProvider timeProvider = new(_fixedNow);
        await using PostgresJobBatchStore store = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true);

        await RunContractSuiteAsync(store, cancellationToken);
    }

    private static async Task RunContractSuiteAsync(IJobBatchStore store, CancellationToken cancellationToken)
    {
        // Schema creation must be idempotent.
        await store.EnsureSchemaAsync(cancellationToken);
        await store.EnsureSchemaAsync(cancellationToken);

        await VerifyParallelBatchLifecycleAsync(store, cancellationToken);
        await VerifySequentialChainFailFastAsync(store, cancellationToken);
        await VerifyChainAllowFailuresAsync(store, cancellationToken);
        await VerifyCancelBatchAsync(store, cancellationToken);
        await VerifyBadInputsAsync(store, cancellationToken);
    }

    private static async Task VerifyParallelBatchLifecycleAsync(
        IJobBatchStore store,
        CancellationToken cancellationToken)
    {
        Guid batchId = Guid.NewGuid();
        JobBatchCallbackSpec thenCb = new("default", "cb.then", "{\"ok\":true}", 3);
        JobBatchCallbackSpec catchCb = new("default", "cb.catch", "{\"ok\":false}", 3);
        JobBatchCallbackSpec finallyCb = new("default", "cb.finally", "{\"done\":true}", 3);

        JobBatchRecord created = await store.CreateBatchAsync(
            new CreateBatchRequest(
                batchId,
                "parallel-export",
                JobBatchMode.Batch,
                AllowFailures: false,
                [
                    new JobBatchItemSpec("default", "item.a", "{\"i\":1}", 3),
                    new JobBatchItemSpec("default", "item.b", "{\"i\":2}", 3),
                ],
                thenCb,
                catchCb,
                finallyCb),
            cancellationToken);

        Assert.Equal(JobBatchStatus.Pending, created.Status);
        Assert.Equal(2, created.PendingJobs);
        Assert.Equal(0, created.CompletedJobs);

        Assert.True(await store.MarkItemDispatchedAsync(batchId, 0, 101, cancellationToken));
        Assert.False(await store.MarkItemDispatchedAsync(batchId, 0, 102, cancellationToken));
        Assert.True(await store.MarkItemDispatchedAsync(batchId, 1, 103, cancellationToken));

        BatchTransitionResult firstComplete = await store.CompleteItemAsync(batchId, 0, cancellationToken);
        Assert.True(firstComplete.Applied);
        Assert.False(firstComplete.BatchFinished);
        Assert.Null(firstComplete.ThenCallback);
        Assert.Null(firstComplete.FinallyCallback);

        // Duplicate completion is ignored (idempotent across worker retries).
        BatchTransitionResult duplicate = await store.CompleteItemAsync(batchId, 0, cancellationToken);
        Assert.False(duplicate.Applied);

        BatchTransitionResult secondComplete = await store.CompleteItemAsync(batchId, 1, cancellationToken);
        Assert.True(secondComplete.Applied);
        Assert.True(secondComplete.BatchFinished);
        Assert.Equal(JobBatchStatus.Completed, secondComplete.Status);
        Assert.NotNull(secondComplete.ThenCallback);
        Assert.Null(secondComplete.CatchCallback);
        Assert.NotNull(secondComplete.FinallyCallback);

        Assert.True(await store.MarkCallbackDispatchedAsync(batchId, "then", cancellationToken));
        Assert.False(await store.MarkCallbackDispatchedAsync(batchId, "then", cancellationToken));
        Assert.True(await store.MarkCallbackDispatchedAsync(batchId, "finally", cancellationToken));
        Assert.False(await store.MarkCallbackDispatchedAsync(batchId, "finally", cancellationToken));

        JobBatchRecord? final = await store.GetBatchAsync(batchId, cancellationToken);
        Assert.NotNull(final);
        Assert.Equal(100, final.ToProgress().ProgressPercent);
        Assert.True(final.ToProgress().IsFinished);

        IReadOnlyList<JobBatchSummary> listed = await store.ListBatchesAsync(10, JobBatchStatus.Completed, cancellationToken);
        Assert.Contains(listed, summary => summary.BatchId == batchId);
    }

    private static async Task VerifySequentialChainFailFastAsync(
        IJobBatchStore store,
        CancellationToken cancellationToken)
    {
        Guid batchId = Guid.NewGuid();
        _ = await store.CreateBatchAsync(
            new CreateBatchRequest(
                batchId,
                "fail-fast-chain",
                JobBatchMode.Chain,
                AllowFailures: false,
                [
                    new JobBatchItemSpec("default", "step.1", "{}", 1),
                    new JobBatchItemSpec("default", "step.2", "{}", 1),
                    new JobBatchItemSpec("default", "step.3", "{}", 1),
                ],
                new JobBatchCallbackSpec("default", "cb.then", "{}", 1),
                new JobBatchCallbackSpec("default", "cb.catch", "{}", 1),
                new JobBatchCallbackSpec("default", "cb.finally", "{}", 1)),
            cancellationToken);

        Assert.True(await store.MarkItemDispatchedAsync(batchId, 0, 201, cancellationToken));

        BatchTransitionResult afterStep0 = await store.CompleteItemAsync(batchId, 0, cancellationToken);
        Assert.True(afterStep0.Applied);
        Assert.NotNull(afterStep0.NextChainItem);
        Assert.Equal(1, afterStep0.NextChainItem.Sequence);

        Assert.True(await store.MarkItemDispatchedAsync(batchId, 1, 202, cancellationToken));
        BatchTransitionResult failedStep1 = await store.FailItemAsync(
            batchId,
            1,
            "InvalidOperationException",
            "boom Bearer super-secret-token-value",
            cancellationToken);

        Assert.True(failedStep1.Applied);
        Assert.True(failedStep1.BatchFinished);
        Assert.Equal(JobBatchStatus.Failed, failedStep1.Status);
        Assert.Null(failedStep1.NextChainItem);
        Assert.Null(failedStep1.ThenCallback);
        Assert.NotNull(failedStep1.CatchCallback);
        Assert.NotNull(failedStep1.FinallyCallback);

        IReadOnlyList<JobBatchItemRecord> items = await store.GetItemsAsync(batchId, cancellationToken);
        Assert.Equal(JobBatchItemStatus.Completed, items[0].Status);
        Assert.Equal(JobBatchItemStatus.Failed, items[1].Status);
        Assert.Equal(JobBatchItemStatus.Skipped, items[2].Status);
        Assert.DoesNotContain("super-secret-token-value", items[1].FailureMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", items[1].FailureMessage ?? string.Empty, StringComparison.Ordinal);
    }

    private static async Task VerifyChainAllowFailuresAsync(
        IJobBatchStore store,
        CancellationToken cancellationToken)
    {
        Guid batchId = Guid.NewGuid();
        _ = await store.CreateBatchAsync(
            new CreateBatchRequest(
                batchId,
                "allow-fail-chain",
                JobBatchMode.Chain,
                AllowFailures: true,
                [
                    new JobBatchItemSpec("default", "step.1", "{}", 1),
                    new JobBatchItemSpec("default", "step.2", "{}", 1),
                ],
                new JobBatchCallbackSpec("default", "cb.then", "{}", 1),
                new JobBatchCallbackSpec("default", "cb.catch", "{}", 1),
                new JobBatchCallbackSpec("default", "cb.finally", "{}", 1)),
            cancellationToken);

        BatchTransitionResult failed0 = await store.FailItemAsync(batchId, 0, "TestError", "soft fail", cancellationToken);
        Assert.True(failed0.Applied);
        Assert.False(failed0.BatchFinished);
        Assert.NotNull(failed0.NextChainItem);
        Assert.Equal(1, failed0.NextChainItem.Sequence);
        Assert.NotNull(failed0.CatchCallback);
        Assert.Null(failed0.FinallyCallback);
        Assert.True(await store.MarkCallbackDispatchedAsync(batchId, "catch", cancellationToken));

        BatchTransitionResult completed1 = await store.CompleteItemAsync(batchId, 1, cancellationToken);
        Assert.True(completed1.Applied);
        Assert.True(completed1.BatchFinished);
        Assert.Equal(JobBatchStatus.Failed, completed1.Status);
        Assert.Null(completed1.ThenCallback);
        Assert.NotNull(completed1.FinallyCallback);
    }

    private static async Task VerifyCancelBatchAsync(
        IJobBatchStore store,
        CancellationToken cancellationToken)
    {
        Guid batchId = Guid.NewGuid();
        _ = await store.CreateBatchAsync(
            new CreateBatchRequest(
                batchId,
                "cancel-me",
                JobBatchMode.Chain,
                AllowFailures: false,
                [new JobBatchItemSpec("default", "step.1", "{}", 1)],
                null,
                null,
                null),
            cancellationToken);

        Assert.True(await store.CancelBatchAsync(batchId, cancellationToken));
        Assert.False(await store.CancelBatchAsync(batchId, cancellationToken));
        Assert.False(await store.MarkItemDispatchedAsync(batchId, 0, 999, cancellationToken));

        JobBatchRecord? record = await store.GetBatchAsync(batchId, cancellationToken);
        Assert.NotNull(record);
        Assert.Equal(JobBatchStatus.Cancelled, record.Status);
        Assert.True(record.ToProgress().IsCancelled);
    }

    private static async Task VerifyBadInputsAsync(
        IJobBatchStore store,
        CancellationToken cancellationToken)
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.CreateBatchAsync(
                new CreateBatchRequest(Guid.Empty, "bad", JobBatchMode.Batch, false, [new("default", "a", "{}", 1)], null, null, null),
                cancellationToken));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.CreateBatchAsync(
                new CreateBatchRequest(Guid.NewGuid(), "   ", JobBatchMode.Batch, false, [new("default", "a", "{}", 1)], null, null, null),
                cancellationToken));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.CreateBatchAsync(
                new CreateBatchRequest(Guid.NewGuid(), new string('x', 129), JobBatchMode.Batch, false, [new("default", "a", "{}", 1)], null, null, null),
                cancellationToken));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.CreateBatchAsync(
                new CreateBatchRequest(Guid.NewGuid(), "empty", JobBatchMode.Batch, false, [], null, null, null),
                cancellationToken));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.ListBatchesAsync(0, null, cancellationToken));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.ListBatchesAsync(1001, null, cancellationToken));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.MarkCallbackDispatchedAsync(Guid.NewGuid(), "unknown", cancellationToken));
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }
}
