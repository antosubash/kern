using System.Text.Json;
using Kern.Core.Idempotency;
using Kern.Core.Locks;
using Kern.Core.Notifications;
using Kern.Core.Webhooks;
using Kern.Data.Idempotency;
using Kern.Data.Locks;
using Kern.Data.Notifications;
using Kern.Data.Outbox;
using Kern.Data.Webhooks;
using Kern.Jobs.Batches;
using Kern.Storage;
using Kern.Storage.Uploads;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;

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

        await VerifyWebhookStoreCompatibilityAsync(connectionString, timeProvider, cancellationToken);
    }

    private static async Task VerifyWebhookStoreCompatibilityAsync(
        string connectionString,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        const string plaintextSecret = "whsec_upgrade_compat_secret_value";
        EphemeralDataProtectionProvider dataProtection = new();

        Guid endpointId;
        Guid deliveryId = Guid.CreateVersion7();

        await using (PostgresWebhookStore seedStore = new(
            connectionString,
            timeProvider,
            dataProtection,
            useClientClock: true))
        {
            await seedStore.EnsureSchemaAsync(cancellationToken);
            WebhookEndpointRecord created = await seedStore.CreateEndpointAsync(
                new WebhookEndpointRegistration(
                    "https://hooks.example.com/upgrade",
                    plaintextSecret,
                    ["task.completed"]),
                cancellationToken);
            endpointId = created.Id;

            _ = await seedStore.CreateDeliveryAsync(
                new WebhookDeliveryWorkItem(deliveryId, endpointId, "task.completed", MaxAttempts: 5),
                cancellationToken);
            _ = await seedStore.RecordAttemptAsync(
                deliveryId,
                new WebhookDeliveryAttemptResult(200, 12.5, Succeeded: true, ErrorType: null),
                nextAttemptAt: null,
                markTerminalFailure: false,
                autoDisableThreshold: 10,
                cancellationToken);
        }

        await using (NpgsqlConnection conn = new(connectionString))
        {
            await conn.OpenAsync(cancellationToken);
            await using NpgsqlCommand cmd = new(
                "SELECT secret_protected FROM kern_webhook_endpoints WHERE id = @id;",
                conn);
            cmd.Parameters.AddWithValue("id", endpointId);
            string? storedSecret = (string?)await cmd.ExecuteScalarAsync(cancellationToken);
            Assert.NotNull(storedSecret);
            Assert.NotEqual(plaintextSecret, storedSecret);
            Assert.DoesNotContain(plaintextSecret, storedSecret, StringComparison.Ordinal);
        }

        await using (PostgresWebhookStore upgradedStore = new(
            connectionString,
            timeProvider,
            dataProtection,
            useClientClock: true))
        {
            await upgradedStore.EnsureSchemaAsync(cancellationToken);
            WebhookEndpointWithSecret? loaded = await upgradedStore.GetEndpointWithSecretAsync(endpointId, cancellationToken);
            Assert.NotNull(loaded);
            Assert.Equal(plaintextSecret, loaded.Secret);
            Assert.Equal(["task.completed"], loaded.Endpoint.EventTypes);

            WebhookDeliveryRecord? delivery = await upgradedStore.GetDeliveryAsync(deliveryId, cancellationToken);
            Assert.NotNull(delivery);
            Assert.Equal(WebhookDeliveryStatus.Delivered, delivery.Status);
            Assert.Equal(1, delivery.Attempts);
            Assert.Equal(200, delivery.LastStatusCode);
        }
    }

    private static async Task<(string RecoveryHash, byte[] CredentialId, string ChallengeHash)> SeedMfaAndPasskeyStoresAsync(
        string connectionString,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        string recoveryHash = Kern.Auth.TotpCrypto.HashNormalizedRecoveryCode("ABCD-EFGH-JKLM-NPQR");
        await using (Kern.Auth.Stores.PostgresTwoFactorStore twoFactorStore = new(connectionString, timeProvider, useClientClock: true))
        {
            await twoFactorStore.EnsureSchemaAsync(cancellationToken);
            await twoFactorStore.UpsertPendingTotpAsync(_sessionUserId, "protected-upgrade-secret", cancellationToken);
            Assert.True(await twoFactorStore.EnableTotpAsync(_sessionUserId, initialTimeStep: 1000, [recoveryHash], cancellationToken));
        }

        byte[] credentialId = [10, 20, 30, 40, 50, 60, 70, 80];
        await using (Kern.Auth.Stores.PostgresPasskeyStore passkeyStore = new(connectionString, timeProvider, useClientClock: true))
        {
            await passkeyStore.EnsureSchemaAsync(cancellationToken);
            Microsoft.AspNetCore.Identity.UserPasskeyInfo passkey = new(
                credentialId,
                [1, 2, 3, 4],
                _fixedNow,
                signCount: 3,
                ["internal"],
                isUserVerified: true,
                isBackupEligible: false,
                isBackedUp: false,
                attestationObject: [5, 6],
                clientDataJson: [7, 8])
            {
                Name = "Upgrade Passkey",
                Aaguid = [9, 10, 11, 12],
            };
            await passkeyStore.AddOrUpdateAsync(_sessionUserId, passkey, cancellationToken);
        }

        const string challengeHash = "aabbccddeeff00112233445566778899aabbccddeeff00112233445566778899";
        await using (Kern.Auth.Stores.PostgresPasskeyChallengeStore challengeStore = new(connectionString, timeProvider, useClientClock: true))
        {
            await challengeStore.EnsureSchemaAsync(cancellationToken);
            await challengeStore.CreateAsync(
                Guid.CreateVersion7(),
                challengeHash,
                Kern.Auth.PasskeyChallengePurposes.Assertion,
                _sessionUserId,
                """{"challenge":"upgrade"}""",
                _fixedNow.AddMinutes(10),
                cancellationToken);
        }

        return (recoveryHash, credentialId, challengeHash);
    }

    private static async Task VerifyUpgradedMfaAndPasskeyStoresAsync(
        string connectionString,
        TimeProvider timeProvider,
        string recoveryHash,
        byte[] credentialId,
        string challengeHash,
        CancellationToken cancellationToken)
    {
        await using (Kern.Auth.Stores.PostgresTwoFactorStore upgradedTwoFactor = new(connectionString, timeProvider, useClientClock: true))
        {
            await upgradedTwoFactor.EnsureSchemaAsync(cancellationToken);
            Kern.Auth.TotpRecord? totp = await upgradedTwoFactor.GetTotpAsync(_sessionUserId, cancellationToken);
            Assert.NotNull(totp);
            Assert.True(totp.IsEnabled);
            Assert.Equal(1000, totp.LastUsedTimeStep);
            Assert.Equal(1, await upgradedTwoFactor.CountRemainingRecoveryCodesAsync(_sessionUserId, cancellationToken));
            Assert.False(await upgradedTwoFactor.TryRecordTotpTimeStepAsync(_sessionUserId, 1000, cancellationToken));
            Assert.True(await upgradedTwoFactor.ConsumeRecoveryCodeAsync(_sessionUserId, recoveryHash, cancellationToken));
        }

        await using (Kern.Auth.Stores.PostgresPasskeyStore upgradedPasskeys = new(connectionString, timeProvider, useClientClock: true))
        {
            await upgradedPasskeys.EnsureSchemaAsync(cancellationToken);
            Microsoft.AspNetCore.Identity.UserPasskeyInfo? passkey = await upgradedPasskeys.FindAsync(_sessionUserId, credentialId, cancellationToken);
            Assert.NotNull(passkey);
            Assert.Equal("Upgrade Passkey", passkey.Name);
            Assert.Equal(3u, passkey.SignCount);
            Assert.False(await upgradedPasskeys.TryUpdateSignCountAsync(_sessionUserId, credentialId, 2, cancellationToken));
            Assert.True(await upgradedPasskeys.TryUpdateSignCountAsync(_sessionUserId, credentialId, 4, cancellationToken));
        }

        await using (Kern.Auth.Stores.PostgresPasskeyChallengeStore upgradedChallenges = new(connectionString, timeProvider, useClientClock: true))
        {
            await upgradedChallenges.EnsureSchemaAsync(cancellationToken);
            Kern.Auth.PasskeyChallengeRecord? consumed = await upgradedChallenges.ConsumeAsync(
                challengeHash,
                Kern.Auth.PasskeyChallengePurposes.Assertion,
                _sessionUserId,
                cancellationToken);
            Assert.NotNull(consumed);
            Assert.Null(await upgradedChallenges.ConsumeAsync(
                challengeHash,
                Kern.Auth.PasskeyChallengePurposes.Assertion,
                _sessionUserId,
                cancellationToken));
        }
    }
}
