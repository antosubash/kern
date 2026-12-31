using System.Text.Json;
using Kern.Core.Idempotency;
using Kern.Core.Locks;
using Kern.Core.Notifications;
using Kern.Data.Idempotency;
using Kern.Data.Locks;
using Kern.Data.Notifications;
using Kern.Data.Outbox;
using Kern.Jobs.Batches;
using Kern.Storage;
using Kern.Storage.Uploads;

namespace Kern.Tests;

public sealed partial class UpgradeCompatibilityTests
{
    private static async Task<Guid> SeedPendingUploadAsync(
        string connectionString,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        Guid uploadId = Guid.CreateVersion7();
        DateTimeOffset now = timeProvider.GetUtcNow();
        await using PostgresPendingUploadStore store = new(connectionString, timeProvider, useClientClock: true);
        await store.EnsureSchemaAsync(cancellationToken);
        await store.CreateAsync(
            new PendingUploadRecord(
                UploadId: uploadId,
                ObjectKey: $"uploads/{uploadId:N}/upgrade.pdf",
                SafeFileName: "upgrade.pdf",
                DeclaredContentType: "application/pdf",
                DeclaredSize: 2048,
                OwnerId: _sessionUserId,
                Status: PendingUploadStatus.Pending,
                CreatedAt: now,
                ExpiresAt: now.AddHours(1),
                ConfirmedAt: null,
                CustomMetadata: StorageObjectMetadata.EmptyMetadata),
            cancellationToken);

        return uploadId;
    }

    private static async Task<Guid> SeedNotificationStoreAsync(
        string connectionString,
        TimeProvider timeProvider,
        string recipientId,
        CancellationToken cancellationToken)
    {
        Guid notificationId = Guid.CreateVersion7();
        await using PostgresNotificationStore store = new(
            connectionString,
            timeProvider,
            useClientClock: true);
        await store.EnsureSchemaAsync(cancellationToken);

        Assert.True(await store.CreateAsync(
            new NotificationRecord(
                notificationId,
                recipientId,
                "task.assigned",
                "Upgrade notification",
                "Persisted before upgrade rollout.",
                "/tasks",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["taskId"] = "42" },
                readAt: null,
                _fixedNow),
            cancellationToken));

        _ = await store.SetPreferenceAsync(recipientId, KernNotificationDefaults.MailChannel, enabled: false, cancellationToken);
        return notificationId;
    }

    private static async Task VerifyUpgradedStoresAsync(
        string connectionString,
        TimeProvider timeProvider,
        string lockName,
        long outboxMessageId,
        string idempotencyScopeHash,
        string idempotencyRequestHash,
        Guid batchId,
        long? jobId,
        Guid pendingUploadId,
        Guid notificationId,
        string notificationRecipientId,
        CancellationToken cancellationToken)
    {
        await using (PostgresLockStore upgradedLockStore = new(
            connectionString,
            timeProvider,
            useClientClock: true))
        {
            await upgradedLockStore.EnsureSchemaAsync(cancellationToken);
            IReadOnlyList<LockSummary> activeLocks = await upgradedLockStore.ListActiveAsync(10, cancellationToken);
            LockSummary persistedLock = Assert.Single(activeLocks);
            Assert.Equal(KernLockValidation.ComputeNameHash(lockName), persistedLock.NameHash);
            Assert.Equal(1, persistedLock.FencingToken);

            Assert.True(await upgradedLockStore.ForceReleaseAsync(lockName, cancellationToken));
            LockAcquireResult reacquired = await upgradedLockStore.TryAcquireAsync(
                lockName,
                Guid.NewGuid(),
                TimeSpan.FromMinutes(5),
                cancellationToken);
            Assert.True(reacquired.Acquired);
            Assert.Equal(2, reacquired.FencingToken);
        }

        await using (PostgresOutboxStore upgradedOutboxStore = new(
            connectionString,
            timeProvider,
            useClientClock: true))
        {
            await upgradedOutboxStore.EnsureSchemaAsync(cancellationToken);
            IReadOnlyList<OutboxClaimedMessage> claimed = await upgradedOutboxStore.ClaimBatchAsync(
                batchSize: 10,
                leaseDuration: TimeSpan.FromMinutes(1),
                workerId: "upgraded-outbox-worker",
                cancellationToken);

            OutboxClaimedMessage persistedOutbox = Assert.Single(claimed);
            Assert.Equal(outboxMessageId, persistedOutbox.Id);
            Assert.Equal("job", persistedOutbox.Kind);
            Assert.Equal("upgrade-outbox-1", persistedOutbox.DedupKey);
            using JsonDocument outboxDoc = JsonDocument.Parse(persistedOutbox.PayloadJson);
            Assert.Equal("before-upgrade", outboxDoc.RootElement.GetProperty("step").GetString());
        }

        await using (PostgresIdempotencyStore upgradedIdempotencyStore = new(
            connectionString,
            timeProvider,
            useClientClock: true))
        {
            await upgradedIdempotencyStore.EnsureSchemaAsync(cancellationToken);
            IdempotencyClaimResult replayed = await upgradedIdempotencyStore.TryClaimAsync(
                idempotencyScopeHash,
                idempotencyRequestHash,
                Guid.NewGuid(),
                TimeSpan.FromMinutes(2),
                cancellationToken);

            Assert.Equal(IdempotencyClaimState.Completed, replayed.State);
            Assert.NotNull(replayed.Response);
            Assert.Equal(201, replayed.Response.StatusCode);
            Assert.Equal(["/api/tasks/99"], replayed.Response.Headers["Location"]);
            Assert.Equal("""{"id":99}""", System.Text.Encoding.UTF8.GetString(replayed.Response.Body));
        }

        await using (PostgresJobBatchStore upgradedBatchStore = new(
            connectionString,
            timeProvider,
            useClientClock: true))
        {
            await upgradedBatchStore.EnsureSchemaAsync(cancellationToken);
            JobBatchRecord? persistedBatch = await upgradedBatchStore.GetBatchAsync(batchId, cancellationToken);
            Assert.NotNull(persistedBatch);
            Assert.Equal("upgrade-batch", persistedBatch.Name);
            Assert.Equal(JobBatchMode.Chain, persistedBatch.Mode);
            Assert.Equal(JobBatchStatus.Running, persistedBatch.Status);
            Assert.Equal(2, persistedBatch.TotalJobs);
            Assert.NotNull(persistedBatch.ThenCallback);

            IReadOnlyList<JobBatchItemRecord> persistedItems = await upgradedBatchStore.GetItemsAsync(batchId, cancellationToken);
            Assert.Equal(2, persistedItems.Count);
            Assert.Equal(JobBatchItemStatus.Dispatched, persistedItems[0].Status);
            Assert.Equal(jobId, persistedItems[0].QueueJobId);
            Assert.Equal(JobBatchItemStatus.Pending, persistedItems[1].Status);
        }

        await using (PostgresPendingUploadStore upgradedPendingUploads = new(
            connectionString,
            timeProvider,
            useClientClock: true))
        {
            await upgradedPendingUploads.EnsureSchemaAsync(cancellationToken);
            PendingUploadRecord? persistedUpload = await upgradedPendingUploads.GetAsync(pendingUploadId, cancellationToken);
            Assert.NotNull(persistedUpload);
            Assert.Equal("upgrade.pdf", persistedUpload.SafeFileName);
            Assert.Equal("application/pdf", persistedUpload.DeclaredContentType);
            Assert.Equal(2048, persistedUpload.DeclaredSize);
            Assert.Equal(PendingUploadStatus.Pending, persistedUpload.Status);
        }

        await using (PostgresNotificationStore upgradedNotifications = new(
            connectionString,
            timeProvider,
            useClientClock: true))
        {
            await upgradedNotifications.EnsureSchemaAsync(cancellationToken);
            NotificationRecord? persistedNotification = await upgradedNotifications.GetByIdAsync(
                notificationId,
                notificationRecipientId,
                cancellationToken);
            Assert.NotNull(persistedNotification);
            Assert.Equal("Upgrade notification", persistedNotification.Title);
            Assert.Equal("42", persistedNotification.Data["taskId"]);
            Assert.False(persistedNotification.IsRead);
            Assert.Equal(1, await upgradedNotifications.GetUnreadCountAsync(notificationRecipientId, cancellationToken));
            Assert.False(await upgradedNotifications.IsChannelEnabledAsync(
                notificationRecipientId,
                KernNotificationDefaults.MailChannel,
                cancellationToken));
        }
    }
}
