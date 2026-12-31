using System.Globalization;
using System.Text.Json;
using Kern.Data.Testing;
using Kern.Jobs;
using Kern.Jobs.Drivers;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class QueueDriverContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task InMemoryQueueDriver_SatisfiesSharedContract()
    {
        FakeTimeProvider timeProvider = new(_fixedNow);
        InMemoryQueueDriver driver = new(timeProvider);

        await RunContractSuiteAsync(driver, timeProvider, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PostgresQueueDriver_SatisfiesSharedContract()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        FakeTimeProvider timeProvider = new(_fixedNow);
        await using PostgresQueueDriver driver = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true);

        await RunContractSuiteAsync(driver, timeProvider, cancellationToken);
    }

    private static async Task RunContractSuiteAsync(
        IQueueDriver driver,
        FakeTimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        // EnsureSchemaAsync must be idempotent.
        await driver.EnsureSchemaAsync(cancellationToken);
        await driver.EnsureSchemaAsync(cancellationToken);

        await VerifyPushAndSizesAsync(driver, cancellationToken);
        await VerifyDelayedPushAsync(driver, timeProvider, cancellationToken);
        await VerifyDeduplicationAsync(driver, cancellationToken);
        await VerifyBulkPushAndFifoOrderAsync(driver, cancellationToken);
        await VerifyBatchReservationRenewReapAndFencingAsync(driver, timeProvider, cancellationToken);
        await VerifyReleaseWithDelayAsync(driver, timeProvider, cancellationToken);
        await VerifyFailAndRetryAsync(driver, cancellationToken);
        await VerifyClearIsolationAsync(driver, cancellationToken);
    }

    private static async Task VerifyPushAndSizesAsync(
        IQueueDriver driver,
        CancellationToken cancellationToken)
    {
        const string queue = "contract:push";

        QueueEnqueueResult result = await driver.PushAsync(
            new QueueEnqueueItem(queue, "test.job", "{\"step\":1}", 3, TimeSpan.Zero, null),
            cancellationToken);

        Assert.True(result.Enqueued);
        Assert.NotNull(result.JobId);

        QueueSizes sizes = await driver.GetSizesAsync(queue, cancellationToken);
        Assert.Equal(queue, sizes.Queue);
        Assert.Equal(1, sizes.Pending);
        Assert.Equal(0, sizes.Delayed);
        Assert.Equal(0, sizes.Reserved);
        Assert.Equal(0, sizes.Failed);

        long cleared = await driver.ClearAsync(queue, cancellationToken);
        Assert.Equal(1, cleared);
    }

    private static async Task VerifyDelayedPushAsync(
        IQueueDriver driver,
        FakeTimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        const string queue = "contract:delay";

        QueueEnqueueResult result = await driver.PushAsync(
            new QueueEnqueueItem(queue, "test.delayed", "{\"step\":\"later\"}", 3, TimeSpan.FromSeconds(30), null),
            cancellationToken);

        Assert.True(result.Enqueued);
        Assert.NotNull(result.JobId);

        QueueSizes beforeAdvance = await driver.GetSizesAsync(queue, cancellationToken);
        Assert.Equal(0, beforeAdvance.Pending);
        Assert.Equal(1, beforeAdvance.Delayed);

        IReadOnlyList<ReservedJob> earlyReserve = await driver.ReserveBatchAsync(
            queue,
            10,
            TimeSpan.FromSeconds(30),
            "worker-a",
            cancellationToken);
        Assert.Empty(earlyReserve);

        timeProvider.Advance(TimeSpan.FromSeconds(31));

        QueueSizes afterAdvance = await driver.GetSizesAsync(queue, cancellationToken);
        Assert.Equal(1, afterAdvance.Pending);
        Assert.Equal(0, afterAdvance.Delayed);

        IReadOnlyList<ReservedJob> claimed = await driver.ReserveBatchAsync(
            queue,
            10,
            TimeSpan.FromSeconds(30),
            "worker-a",
            cancellationToken);
        ReservedJob job = Assert.Single(claimed);
        Assert.Equal(result.JobId, job.Id);
        Assert.Equal(1, job.Attempts);

        Assert.True(await driver.AckAsync(job.Id, job.LeaseToken, cancellationToken));
    }

    private static async Task VerifyDeduplicationAsync(
        IQueueDriver driver,
        CancellationToken cancellationToken)
    {
        const string queue = "contract:dedup";
        const string dedupKey = "order:42";

        QueueEnqueueResult first = await driver.PushAsync(
            new QueueEnqueueItem(queue, "test.dedup", "{\"orderId\":42}", 3, TimeSpan.Zero, dedupKey),
            cancellationToken);
        Assert.True(first.Enqueued);
        Assert.NotNull(first.JobId);

        QueueEnqueueResult duplicate = await driver.PushAsync(
            new QueueEnqueueItem(queue, "test.dedup", "{\"orderId\":42}", 3, TimeSpan.Zero, dedupKey),
            cancellationToken);
        Assert.False(duplicate.Enqueued);
        Assert.Null(duplicate.JobId);

        IReadOnlyList<ReservedJob> claimed = await driver.ReserveBatchAsync(
            queue,
            5,
            TimeSpan.FromSeconds(30),
            "worker-a",
            cancellationToken);
        ReservedJob job = Assert.Single(claimed);
        Assert.Equal(first.JobId, job.Id);

        // Key remains active while the job is reserved.
        QueueEnqueueResult whileReserved = await driver.PushAsync(
            new QueueEnqueueItem(queue, "test.dedup", "{\"orderId\":42}", 3, TimeSpan.Zero, dedupKey),
            cancellationToken);
        Assert.False(whileReserved.Enqueued);
        Assert.Null(whileReserved.JobId);

        Assert.True(await driver.AckAsync(job.Id, job.LeaseToken, cancellationToken));

        QueueEnqueueResult afterAck = await driver.PushAsync(
            new QueueEnqueueItem(queue, "test.dedup", "{\"orderId\":42}", 3, TimeSpan.Zero, dedupKey),
            cancellationToken);
        Assert.True(afterAck.Enqueued);
        Assert.NotNull(afterAck.JobId);

        Assert.Equal(1, await driver.ClearAsync(queue, cancellationToken));
    }

    private static async Task VerifyBulkPushAndFifoOrderAsync(
        IQueueDriver driver,
        CancellationToken cancellationToken)
    {
        const string queue = "contract:bulk";
        const int totalItems = 25;
        const int duplicateIndex = 12;

        List<QueueEnqueueItem> items = new(totalItems);
        List<string> expectedPayloads = new(totalItems - 1);

        for (int i = 0; i < totalItems; i++)
        {
            string payload = $"{{\"seq\":{i.ToString(CultureInfo.InvariantCulture)}}}";
            string? dedupKey = i is 5 or duplicateIndex ? "bulk-duplicate-key" : null;
            items.Add(new QueueEnqueueItem(queue, "test.bulk", payload, 3, TimeSpan.Zero, dedupKey));

            if (i != duplicateIndex)
            {
                expectedPayloads.Add(payload);
            }
        }

        int inserted = await driver.PushBulkAsync(items, cancellationToken);
        Assert.Equal(totalItems - 1, inserted);
        Assert.True(inserted < totalItems);

        QueueSizes sizes = await driver.GetSizesAsync(queue, cancellationToken);
        Assert.Equal(totalItems - 1, sizes.Pending);

        IReadOnlyList<ReservedJob> firstBatch = await driver.ReserveBatchAsync(
            queue,
            10,
            TimeSpan.FromSeconds(30),
            "worker-a",
            cancellationToken);
        Assert.Equal(10, firstBatch.Count);

        IReadOnlyList<ReservedJob> secondBatch = await driver.ReserveBatchAsync(
            queue,
            20,
            TimeSpan.FromSeconds(30),
            "worker-a",
            cancellationToken);
        Assert.Equal(totalItems - 11, secondBatch.Count);

        List<ReservedJob> allReserved = [.. firstBatch, .. secondBatch];
        HashSet<Guid> distinctTokens = [];

        for (int i = 0; i < allReserved.Count; i++)
        {
            Assert.True(distinctTokens.Add(allReserved[i].LeaseToken));
            Assert.Equal(1, allReserved[i].Attempts);
            Assert.Equal(GetJsonIntProperty(expectedPayloads[i], "seq"), GetJsonIntProperty(allReserved[i].PayloadJson, "seq"));
            Assert.True(await driver.AckAsync(allReserved[i].Id, allReserved[i].LeaseToken, cancellationToken));
        }

        QueueSizes afterAck = await driver.GetSizesAsync(queue, cancellationToken);
        Assert.Equal(0, afterAck.Pending);
        Assert.Equal(0, afterAck.Reserved);
    }

    private static async Task VerifyBatchReservationRenewReapAndFencingAsync(
        IQueueDriver driver,
        FakeTimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        const string queue = "contract:fencing";
        TimeSpan lease = TimeSpan.FromSeconds(30);

        QueueEnqueueResult first = await driver.PushAsync(
            new QueueEnqueueItem(queue, "test.lease", "{\"n\":1}", 3, TimeSpan.Zero, null),
            cancellationToken);
        Assert.True(first.Enqueued);

        // Renew before initial expiry so reap does not reclaim it.
        IReadOnlyList<ReservedJob> initialClaim = await driver.ReserveBatchAsync(
            queue,
            1,
            lease,
            "worker-a",
            cancellationToken);
        ReservedJob jobA = Assert.Single(initialClaim);
        Guid tokenA = jobA.LeaseToken;
        Assert.Equal(1, jobA.Attempts);

        timeProvider.Advance(TimeSpan.FromSeconds(20));
        Assert.True(await driver.RenewLeaseAsync(jobA.Id, tokenA, lease, cancellationToken));

        // Past the original 30s expiry, but within the renewed window (20s + 30s = 50s).
        timeProvider.Advance(TimeSpan.FromSeconds(15));
        int reapedWhileRenewed = await driver.ReapExpiredLeasesAsync(cancellationToken);
        Assert.Equal(0, reapedWhileRenewed);

        QueueSizes stillReserved = await driver.GetSizesAsync(queue, cancellationToken);
        Assert.Equal(1, stillReserved.Reserved);
        Assert.Equal(0, stillReserved.Pending);

        // Advance past the renewed expiry so reap resets the lease.
        timeProvider.Advance(TimeSpan.FromSeconds(20));
        int reapedAfterExpiry = await driver.ReapExpiredLeasesAsync(cancellationToken);
        Assert.Equal(1, reapedAfterExpiry);

        IReadOnlyList<ReservedJob> reclaimed = await driver.ReserveBatchAsync(
            queue,
            1,
            lease,
            "worker-b",
            cancellationToken);
        ReservedJob jobB = Assert.Single(reclaimed);
        Guid tokenB = jobB.LeaseToken;

        Assert.Equal(jobA.Id, jobB.Id);
        Assert.NotEqual(tokenA, tokenB);
        Assert.Equal(2, jobB.Attempts);

        // Fencing: Worker A's stale token must be rejected by every lease-guarded operation.
        Assert.False(await driver.RenewLeaseAsync(jobA.Id, tokenA, lease, cancellationToken));
        Assert.False(await driver.AckAsync(jobA.Id, tokenA, cancellationToken));
        Assert.False(await driver.ReleaseAsync(jobA.Id, tokenA, TimeSpan.FromSeconds(5), cancellationToken));
        Assert.False(await driver.FailAsync(jobA.Id, tokenA, "StaleError", "should not apply", cancellationToken));

        QueueSizes afterStaleCalls = await driver.GetSizesAsync(queue, cancellationToken);
        Assert.Equal(1, afterStaleCalls.Reserved);
        Assert.Equal(0, afterStaleCalls.Pending);
        Assert.Equal(0, afterStaleCalls.Delayed);
        Assert.Equal(0, afterStaleCalls.Failed);

        // Worker B still owns the lease and can acknowledge cleanly.
        Assert.True(await driver.AckAsync(jobB.Id, tokenB, cancellationToken));
    }

    private static async Task VerifyReleaseWithDelayAsync(
        IQueueDriver driver,
        FakeTimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        const string queue = "contract:release";

        _ = await driver.PushAsync(
            new QueueEnqueueItem(queue, "test.release", "{\"n\":1}", 3, TimeSpan.Zero, null),
            cancellationToken);

        IReadOnlyList<ReservedJob> claimed = await driver.ReserveBatchAsync(
            queue,
            1,
            TimeSpan.FromSeconds(30),
            "worker-a",
            cancellationToken);
        ReservedJob job = Assert.Single(claimed);

        Assert.True(await driver.ReleaseAsync(job.Id, job.LeaseToken, TimeSpan.FromSeconds(45), cancellationToken));

        QueueSizes afterRelease = await driver.GetSizesAsync(queue, cancellationToken);
        Assert.Equal(0, afterRelease.Reserved);
        Assert.Equal(0, afterRelease.Pending);
        Assert.Equal(1, afterRelease.Delayed);

        timeProvider.Advance(TimeSpan.FromSeconds(46));

        QueueSizes afterDelay = await driver.GetSizesAsync(queue, cancellationToken);
        Assert.Equal(1, afterDelay.Pending);
        Assert.Equal(0, afterDelay.Delayed);

        Assert.Equal(1, await driver.ClearAsync(queue, cancellationToken));
    }

    private static async Task VerifyFailAndRetryAsync(
        IQueueDriver driver,
        CancellationToken cancellationToken)
    {
        const string queue = "contract:failed";

        _ = await driver.PushAsync(
            new QueueEnqueueItem(queue, "test.fail", "{\"id\":1}", 3, TimeSpan.Zero, null),
            cancellationToken);

        IReadOnlyList<ReservedJob> claimed = await driver.ReserveBatchAsync(
            queue,
            1,
            TimeSpan.FromSeconds(30),
            "worker-a",
            cancellationToken);
        ReservedJob job = Assert.Single(claimed);

        Assert.True(await driver.FailAsync(
            job.Id,
            job.LeaseToken,
            "InvalidOperationException",
            "Simulated transient outage.",
            cancellationToken));

        QueueSizes sizesAfterFail = await driver.GetSizesAsync(queue, cancellationToken);
        Assert.Equal(0, sizesAfterFail.Pending);
        Assert.Equal(0, sizesAfterFail.Reserved);
        Assert.Equal(1, sizesAfterFail.Failed);

        IReadOnlyList<FailedJobRecord> failedRecords = await driver.GetFailedAsync(10, cancellationToken);
        FailedJobRecord failed = Assert.Single(failedRecords);
        Assert.Equal(queue, failed.Queue);
        Assert.Equal("test.fail", failed.JobType);
        Assert.Equal(1, GetJsonIntProperty(failed.PayloadJson, "id"));
        Assert.Equal("InvalidOperationException", failed.ExceptionType);
        Assert.Equal("Simulated transient outage.", failed.ExceptionMessage);
        Assert.Equal(1, failed.Attempts);

        // Retrying an unknown failed job ID returns 0.
        Assert.Equal(0, await driver.RetryFailedAsync(999999, cancellationToken));

        // Retrying by ID moves it back to Pending with Attempts reset to 0 (so next reserve yields Attempts = 1).
        Assert.Equal(1, await driver.RetryFailedAsync(failed.Id, cancellationToken));

        QueueSizes sizesAfterRetry = await driver.GetSizesAsync(queue, cancellationToken);
        Assert.Equal(1, sizesAfterRetry.Pending);
        Assert.Equal(0, sizesAfterRetry.Failed);

        IReadOnlyList<ReservedJob> retriedClaim = await driver.ReserveBatchAsync(
            queue,
            1,
            TimeSpan.FromSeconds(30),
            "worker-b",
            cancellationToken);
        ReservedJob retriedJob = Assert.Single(retriedClaim);
        Assert.Equal(1, retriedJob.Attempts);
        Assert.True(await driver.AckAsync(retriedJob.Id, retriedJob.LeaseToken, cancellationToken));

        // Verify RetryFailedAsync(null) retries all failed jobs.
        _ = await driver.PushAsync(
            new QueueEnqueueItem(queue, "test.fail", "{\"id\":2}", 3, TimeSpan.Zero, "dup-lookup-key"),
            cancellationToken);
        long? foundId = await driver.FindByDeduplicationKeyAsync(queue, "dup-lookup-key", cancellationToken);
        Assert.NotNull(foundId);
        Assert.Null(await driver.FindByDeduplicationKeyAsync(queue, "missing-key", cancellationToken));

        _ = await driver.PushAsync(
            new QueueEnqueueItem(queue, "test.fail", "{\"id\":3}", 3, TimeSpan.Zero, null),
            cancellationToken);

        IReadOnlyList<ReservedJob> pair = await driver.ReserveBatchAsync(
            queue,
            2,
            TimeSpan.FromSeconds(30),
            "worker-a",
            cancellationToken);
        Assert.Equal(2, pair.Count);

        // Verify ReleaseAsync with preserveAttempt does not burn an attempt.
        ReservedJob preserveTarget = pair[0];
        Assert.Equal(1, preserveTarget.Attempts);
        Assert.True(await driver.ReleaseAsync(preserveTarget.Id, preserveTarget.LeaseToken, TimeSpan.Zero, cancellationToken, preserveAttempt: true));
        ReservedJob reclaimed = Assert.Single(await driver.ReserveBatchAsync(queue, 1, TimeSpan.FromSeconds(30), "worker-b", cancellationToken));
        Assert.Equal(preserveTarget.Id, reclaimed.Id);
        Assert.Equal(1, reclaimed.Attempts);

        Assert.True(await driver.FailAsync(reclaimed.Id, reclaimed.LeaseToken, "TestError", "failed batch item", cancellationToken));
        Assert.True(await driver.FailAsync(pair[1].Id, pair[1].LeaseToken, "TestError", "failed batch item", cancellationToken));

        Assert.Equal(2, (await driver.GetSizesAsync(queue, cancellationToken)).Failed);
        Assert.Equal(2, await driver.RetryFailedAsync(null, cancellationToken));

        QueueSizes afterRetryAll = await driver.GetSizesAsync(queue, cancellationToken);
        Assert.Equal(0, afterRetryAll.Failed);
        Assert.Equal(2, afterRetryAll.Pending);

        // Verify ForgetFailedAsync single and all.
        IReadOnlyList<ReservedJob> toForget = await driver.ReserveBatchAsync(queue, 2, TimeSpan.FromSeconds(30), "worker-a", cancellationToken);
        foreach (ReservedJob item in toForget)
        {
            Assert.True(await driver.FailAsync(item.Id, item.LeaseToken, "ForgetError", "forget me", cancellationToken));
        }

        IReadOnlyList<FailedJobRecord> forgetList = await driver.GetFailedAsync(10, cancellationToken);
        Assert.Equal(2, forgetList.Count);
        Assert.Equal(0, await driver.ForgetFailedAsync(999999, cancellationToken));
        Assert.Equal(1, await driver.ForgetFailedAsync(forgetList[0].Id, cancellationToken));
        Assert.Equal(1, await driver.ForgetFailedAsync(null, cancellationToken));
        Assert.Equal(0, (await driver.GetSizesAsync(queue, cancellationToken)).Failed);
    }

    private static async Task VerifyClearIsolationAsync(
        IQueueDriver driver,
        CancellationToken cancellationToken)
    {
        const string targetQueue = "contract:clear-target";
        const string otherQueue = "contract:clear-other";

        _ = await driver.PushAsync(
            new QueueEnqueueItem(targetQueue, "test.clear", "{\"q\":1}", 3, TimeSpan.Zero, null),
            cancellationToken);
        _ = await driver.PushAsync(
            new QueueEnqueueItem(targetQueue, "test.clear", "{\"q\":2}", 3, TimeSpan.FromMinutes(1), null),
            cancellationToken);
        _ = await driver.PushAsync(
            new QueueEnqueueItem(otherQueue, "test.clear", "{\"q\":3}", 3, TimeSpan.Zero, null),
            cancellationToken);

        long cleared = await driver.ClearAsync(targetQueue, cancellationToken);
        Assert.Equal(2, cleared);

        QueueSizes targetSizes = await driver.GetSizesAsync(targetQueue, cancellationToken);
        Assert.Equal(0, targetSizes.Pending);
        Assert.Equal(0, targetSizes.Delayed);
        Assert.Equal(0, targetSizes.Reserved);

        QueueSizes otherSizes = await driver.GetSizesAsync(otherQueue, cancellationToken);
        Assert.Equal(1, otherSizes.Pending);

        Assert.Equal(1, await driver.ClearAsync(otherQueue, cancellationToken));
    }

    private static int GetJsonIntProperty(string json, string propertyName)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty(propertyName).GetInt32();
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }
}
