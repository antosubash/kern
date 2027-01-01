using System.Text.Json;
using System.Xml.Linq;
using Kern.AI;
using Kern.AI.Stores;
using Kern.Auth;
using Kern.Auth.Stores;
using Kern.Cache;
using Kern.Cache.Stores;
using Kern.Core.Idempotency;
using Kern.Core.Locks;
using Kern.Data.Idempotency;
using Kern.Data.Locks;
using Kern.Data.Outbox;
using Kern.Data.Testing;
using Kern.Jobs;
using Kern.Jobs.Batches;
using Kern.Jobs.Drivers;
using Kern.Jobs.Scheduling;
using Kern.Jobs.Workflows;
using Kern.Playground.Data;
using Kern.RateLimiting;
using Kern.RateLimiting.Stores;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed partial class UpgradeCompatibilityTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _queueName = "default";
    private const string _jobType = "upgrade-probe";
    private const string _jobPayload = "{\"step\":\"before-upgrade\"}";
    private const string _workflowName = "upgrade-workflow";
    private const string _workflowInput = "{\"orderId\":42}";
    private const string _scheduleName = "upgrade-schedule";
    private const string _agentSessionId = "upgrade-agent-session-1";
    private const string _agentName = "upgrade-assistant";
    private const string _agentStateJson = "{\"messages\":[{\"role\":\"user\",\"text\":\"before-upgrade\"}]}";
    private const string _dataProtectionKeyName = "key-upgrade-probe";
    private const string _sessionKeyHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string _sessionUserId = "user-upgrade-probe";
    private const string _cacheKey = "upgrade-probe:entry";
    private const string _cachePrefix = "upgrade-compat";
    private const string _rateLimitPartition = "upgrade-probe:partition";
    private const string _lockName = "upgrade-probe:lock";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly byte[] _ticketBytes = "serialized-auth-ticket-payload"u8.ToArray();
    private static readonly byte[] _cachePayload = "cached-bytes-before-upgrade"u8.ToArray();

    [Fact]
    public async Task ExistingPostgresData_SurvivesRepeatedMigrationsAndStoreReinitialization()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(
            GetAdminConnectionString(),
            cancellationToken: cancellationToken);

        FakeTimeProvider timeProvider = new(_fixedNow);
        Guid workflowRunId = Guid.CreateVersion7();
        Guid sessionId = Guid.CreateVersion7();
        DateTimeOffset sessionExpiresAt = _fixedNow.AddHours(2);
        XElement expectedKeyElement = new(
            "key",
            new XAttribute("id", "11111111-2222-3333-4444-555555555555"),
            new XAttribute("version", "1"));
        string expectedKeyXml = expectedKeyElement.ToString(SaveOptions.DisableFormatting);
        KernCacheOptions cacheOptions = new()
        {
            KeyPrefix = _cachePrefix,
            DefaultExpiration = TimeSpan.FromHours(1),
        };

        int taskId;
        long? jobId;

        // Phase 1: simulate a node before upgrade creating schemas and persisting data.
        await using (PlaygroundDbContext dbContext = CreateDbContext(database.ConnectionString))
        {
            await dbContext.Database.MigrateAsync(cancellationToken);

            TaskEntity task = new()
            {
                Title = "Verify upgrade durability",
                Notes = "Persisted before upgrade rollout.",
                Done = false,
                CreatedAt = _fixedNow,
            };
            dbContext.Tasks.Add(task);
            await dbContext.SaveChangesAsync(cancellationToken);
            taskId = task.Id;
        }

        await using (PostgresQueueDriver queueDriver = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true))
        {
            await queueDriver.EnsureSchemaAsync(cancellationToken);
            QueueEnqueueResult enqueued = await queueDriver.PushAsync(
                new QueueEnqueueItem(_queueName, _jobType, _jobPayload, MaxAttempts: 3, TimeSpan.Zero, DeduplicationKey: "upgrade-job-1"),
                cancellationToken);

            Assert.True(enqueued.Enqueued);
            Assert.NotNull(enqueued.JobId);
            jobId = enqueued.JobId;
        }

        Guid batchId = Guid.CreateVersion7();
        await using (PostgresJobBatchStore batchStore = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true))
        {
            await batchStore.EnsureSchemaAsync(cancellationToken);
            _ = await batchStore.CreateBatchAsync(
                new CreateBatchRequest(
                    batchId,
                    "upgrade-batch",
                    JobBatchMode.Chain,
                    AllowFailures: false,
                    [
                        new JobBatchItemSpec(_queueName, _jobType, _jobPayload, MaxAttempts: 3),
                        new JobBatchItemSpec(_queueName, _jobType, _jobPayload, MaxAttempts: 3),
                    ],
                    ThenCallback: new JobBatchCallbackSpec(_queueName, _jobType, _jobPayload, MaxAttempts: 3),
                    CatchCallback: null,
                    FinallyCallback: null),
                cancellationToken);
            Assert.True(await batchStore.MarkItemDispatchedAsync(batchId, 0, jobId.Value, cancellationToken));
        }

        await using (PostgresWorkflowStore workflowStore = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true))
        {
            await workflowStore.EnsureSchemaAsync(cancellationToken);
            WorkflowStartResult started = await workflowStore.CreateRunAsync(
                new WorkflowCreateRequest(workflowRunId, _workflowName, _queueName, _workflowInput, MaxAttempts: 3, DeduplicationKey: "upgrade-wf-1"),
                cancellationToken);

            Assert.True(started.Created);
            Assert.Equal(workflowRunId, started.RunId);
        }

        ScheduleDefinition scheduleDefinition = new(_scheduleName, "0 * * * *", "UTC", _jobType, _queueName);
        await using (PostgresScheduleStore scheduleStore = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true))
        {
            await scheduleStore.EnsureSchemaAsync(cancellationToken);
            await scheduleStore.SyncSchedulesAsync(
                [scheduleDefinition],
                static (_, now) => now.AddHours(1),
                cancellationToken);
        }

        await using (PostgresAgentSessionStore agentSessionStore = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true))
        {
            await agentSessionStore.EnsureSchemaAsync(cancellationToken);
            AgentSessionSaveResult saved = await agentSessionStore.SaveAsync(
                _agentSessionId,
                _agentName,
                _agentStateJson,
                expectedVersion: 0,
                cancellationToken);

            Assert.True(saved.Saved);
            Assert.Equal(1, saved.Version);
        }

        using (PostgresDataProtectionKeyRepository keyRepository = new(database.ConnectionString, timeProvider))
        {
            keyRepository.StoreElement(expectedKeyElement, _dataProtectionKeyName);
        }

        await using (PostgresAuthSessionStore sessionStore = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true))
        {
            await sessionStore.EnsureSchemaAsync(cancellationToken);
            await sessionStore.CreateAsync(
                sessionId,
                _sessionKeyHash,
                _sessionUserId,
                _ticketBytes,
                sessionExpiresAt,
                cancellationToken);
        }

        Guid apiTokenId = Guid.CreateVersion7();
        const string apiTokenHash = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        await using (PostgresApiTokenStore tokenStore = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true))
        {
            await tokenStore.EnsureSchemaAsync(cancellationToken);
            _ = await tokenStore.CreateAsync(
                apiTokenId,
                apiTokenHash,
                _sessionUserId,
                "Upgrade Probe Token",
                ["tasks:read"],
                sessionExpiresAt,
                cancellationToken);
        }

        Guid authTokenId = Guid.CreateVersion7();
        const string authTokenHash = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";
        await using (PostgresAuthTokenStore authTokenStore = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true))
        {
            await authTokenStore.EnsureSchemaAsync(cancellationToken);
            _ = await authTokenStore.CreateAsync(
                authTokenId,
                authTokenHash,
                _sessionUserId,
                AuthTokenPurposes.EmailVerify,
                sessionExpiresAt,
                cancellationToken);
        }

        await using (PostgresCacheStore cacheStore = new(
            database.ConnectionString,
            cacheOptions,
            timeProvider,
            useClientClock: true))
        {
            await cacheStore.EnsureSchemaAsync(cancellationToken);
            await cacheStore.SetAsync(
                _cacheKey,
                _cachePayload,
                new DistributedCacheEntryOptions { AbsoluteExpiration = _fixedNow.AddHours(1) },
                cancellationToken);
        }

        await using (PostgresRateLimitStore rateLimitStore = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true))
        {
            await rateLimitStore.EnsureSchemaAsync(cancellationToken);
            RateLimitAcquireResult firstHit = await rateLimitStore.TryAcquireFixedWindowAsync(
                _rateLimitPartition,
                permitLimit: 5,
                window: TimeSpan.FromMinutes(10),
                permitCount: 1,
                cancellationToken);

            Assert.True(firstHit.Acquired);
            Assert.Equal(1, firstHit.CurrentCount);
        }

        await using (PostgresLockStore lockStore = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true))
        {
            await lockStore.EnsureSchemaAsync(cancellationToken);
            LockAcquireResult lockResult = await lockStore.TryAcquireAsync(
                _lockName,
                Guid.NewGuid(),
                TimeSpan.FromMinutes(10),
                cancellationToken);

            Assert.True(lockResult.Acquired);
            Assert.Equal(1, lockResult.FencingToken);
        }

        long outboxMessageId;
        await using (PostgresOutboxStore outboxStore = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true))
        {
            await outboxStore.EnsureSchemaAsync(cancellationToken);
            OutboxEnqueueResult enqueuedOutbox = await outboxStore.InsertAsync(
                new OutboxEnqueueRequest("job", """{"step":"before-upgrade"}""", DedupKey: "upgrade-outbox-1"),
                transaction: null,
                cancellationToken);

            Assert.True(enqueuedOutbox.Enqueued);
            Assert.NotNull(enqueuedOutbox.Id);
            outboxMessageId = enqueuedOutbox.Id.Value;
        }

        string idempotencyScopeHash = KernIdempotencyValidation.ComputeScopeHash("upgrade-idem-1", _sessionUserId, "POST", "/api/tasks");
        string idempotencyRequestHash = KernIdempotencyValidation.ComputeRequestHash("POST", "/api/tasks", "", "application/json", [1, 2]);
        await using (PostgresIdempotencyStore idempotencyStore = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true))
        {
            await idempotencyStore.EnsureSchemaAsync(cancellationToken);
            Guid ownerToken = Guid.NewGuid();
            IdempotencyClaimResult claim = await idempotencyStore.TryClaimAsync(
                idempotencyScopeHash,
                idempotencyRequestHash,
                ownerToken,
                TimeSpan.FromMinutes(2),
                cancellationToken);
            Assert.Equal(IdempotencyClaimState.Claimed, claim.State);

            bool completed = await idempotencyStore.CompleteAsync(
                idempotencyScopeHash,
                ownerToken,
                idempotencyRequestHash,
                new IdempotencyRecord(
                    201,
                    "application/json",
                    new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase) { ["Location"] = ["/api/tasks/99"] },
                    """{"id":99}"""u8.ToArray()),
                TimeSpan.FromHours(1),
                cancellationToken);
            Assert.True(completed);
        }

        Guid pendingUploadId = await SeedPendingUploadAsync(database.ConnectionString, timeProvider, cancellationToken);
        (string mfaRecoveryHash, byte[] mfaCredentialId, string mfaChallengeHash) =
            await SeedMfaAndPasskeyStoresAsync(database.ConnectionString, timeProvider, cancellationToken);

        // Phase 2: simulate upgraded nodes re-running migrations/schema init on the same database.
        await using (PlaygroundDbContext upgradedDbContext = CreateDbContext(database.ConnectionString))
        {
            await upgradedDbContext.Database.MigrateAsync(cancellationToken);

            TaskEntity persistedTask = await upgradedDbContext.Tasks.SingleAsync(
                item => item.Id == taskId,
                cancellationToken);

            Assert.Equal("Verify upgrade durability", persistedTask.Title);
            Assert.Equal("Persisted before upgrade rollout.", persistedTask.Notes);
            Assert.False(persistedTask.Done);
            Assert.Equal(_fixedNow, persistedTask.CreatedAt);
        }

        await using (PostgresQueueDriver upgradedQueueDriver = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true))
        {
            await upgradedQueueDriver.EnsureSchemaAsync(cancellationToken);
            QueueSizes sizes = await upgradedQueueDriver.GetSizesAsync(_queueName, cancellationToken);

            Assert.Equal(1, sizes.Pending);
            Assert.Equal(0, sizes.Delayed);
            Assert.Equal(0, sizes.Reserved);
            Assert.Equal(0, sizes.Failed);

            IReadOnlyList<ReservedJob> reserved = await upgradedQueueDriver.ReserveBatchAsync(
                _queueName,
                batchSize: 1,
                lease: TimeSpan.FromMinutes(1),
                workerId: "upgraded-worker",
                cancellationToken);

            ReservedJob persistedJob = Assert.Single(reserved);
            Assert.Equal(jobId, persistedJob.Id);
            Assert.Equal(_jobType, persistedJob.JobType);
            using JsonDocument payloadDoc = JsonDocument.Parse(persistedJob.PayloadJson);
            Assert.Equal("before-upgrade", payloadDoc.RootElement.GetProperty("step").GetString());
        }

        await using (PostgresWorkflowStore upgradedWorkflowStore = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true))
        {
            await upgradedWorkflowStore.EnsureSchemaAsync(cancellationToken);
            WorkflowRunDetails? details = await upgradedWorkflowStore.GetDetailsAsync(workflowRunId, cancellationToken);

            Assert.NotNull(details);
            Assert.Equal(workflowRunId, details.Run.RunId);
            Assert.Equal(_workflowName, details.Run.WorkflowName);
            Assert.Equal(_queueName, details.Run.Queue);
            Assert.Equal(WorkflowStatus.Pending, details.Run.Status);
        }

        await using (PostgresScheduleStore upgradedScheduleStore = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true))
        {
            await upgradedScheduleStore.EnsureSchemaAsync(cancellationToken);
            ScheduleState? persistedSchedule = await upgradedScheduleStore.GetAsync(_scheduleName, cancellationToken);

            Assert.NotNull(persistedSchedule);
            Assert.Equal(_scheduleName, persistedSchedule.Name);
            Assert.Equal("0 * * * *", persistedSchedule.CronExpression);
            Assert.Equal("UTC", persistedSchedule.TimeZone);
            Assert.Equal(_fixedNow.AddHours(1), persistedSchedule.NextRunAt);
        }

        await using (PostgresAgentSessionStore upgradedAgentSessionStore = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true))
        {
            await upgradedAgentSessionStore.EnsureSchemaAsync(cancellationToken);
            AgentSessionRecord? persistedAgentSession = await upgradedAgentSessionStore.GetAsync(
                _agentSessionId,
                cancellationToken);

            Assert.NotNull(persistedAgentSession);
            Assert.Equal(_agentSessionId, persistedAgentSession.SessionId);
            Assert.Equal(_agentName, persistedAgentSession.AgentName);
            Assert.Equal(1, persistedAgentSession.Version);
            Assert.Equal(_fixedNow, persistedAgentSession.CreatedAt);
            Assert.Equal(_fixedNow, persistedAgentSession.UpdatedAt);
            using JsonDocument agentStateDoc = JsonDocument.Parse(persistedAgentSession.StateJson);
            Assert.Equal(
                "before-upgrade",
                agentStateDoc.RootElement.GetProperty("messages")[0].GetProperty("text").GetString());
        }

        using (PostgresDataProtectionKeyRepository upgradedKeyRepository = new(database.ConnectionString, timeProvider))
        {
            IReadOnlyCollection<XElement> elements = upgradedKeyRepository.GetAllElements();
            XElement persistedKey = Assert.Single(elements);

            Assert.Equal(expectedKeyXml, persistedKey.ToString(SaveOptions.DisableFormatting));
        }

        await using (PostgresAuthSessionStore upgradedSessionStore = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true))
        {
            await upgradedSessionStore.EnsureSchemaAsync(cancellationToken);
            AuthSessionRecord? persistedSession = await upgradedSessionStore.GetActiveByKeyHashAsync(
                _sessionKeyHash,
                cancellationToken);

            Assert.NotNull(persistedSession);
            Assert.Equal(sessionId, persistedSession.SessionId);
            Assert.Equal(_sessionUserId, persistedSession.UserId);
            Assert.Equal(_ticketBytes, persistedSession.TicketBytes);
            Assert.Equal(sessionExpiresAt, persistedSession.ExpiresAt);
            Assert.Null(persistedSession.RevokedAt);
        }

        await using (PostgresApiTokenStore upgradedTokenStore = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true))
        {
            await upgradedTokenStore.EnsureSchemaAsync(cancellationToken);
            ApiTokenSummary? persistedToken = await upgradedTokenStore.ValidateAndTouchByHashAsync(
                apiTokenHash,
                cancellationToken);

            Assert.NotNull(persistedToken);
            Assert.Equal(apiTokenId, persistedToken.TokenId);
            Assert.Equal(_sessionUserId, persistedToken.UserId);
            Assert.Equal("Upgrade Probe Token", persistedToken.Name);
            Assert.Equal(["tasks:read"], persistedToken.Scopes);
            Assert.Equal(sessionExpiresAt, persistedToken.ExpiresAt);
            Assert.Null(persistedToken.RevokedAt);
        }

        await using (PostgresAuthTokenStore upgradedAuthTokenStore = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true))
        {
            await upgradedAuthTokenStore.EnsureSchemaAsync(cancellationToken);
            AuthTokenRecord? consumedAuthToken = await upgradedAuthTokenStore.ConsumeByHashAsync(
                authTokenHash,
                AuthTokenPurposes.EmailVerify,
                cancellationToken);

            Assert.NotNull(consumedAuthToken);
            Assert.Equal(authTokenId, consumedAuthToken.TokenId);
            Assert.Equal(_sessionUserId, consumedAuthToken.UserId);
            Assert.Equal(AuthTokenPurposes.EmailVerify, consumedAuthToken.Purpose);
            Assert.Equal(sessionExpiresAt, consumedAuthToken.ExpiresAt);
            Assert.NotNull(consumedAuthToken.ConsumedAt);
        }

        await using (PostgresCacheStore upgradedCacheStore = new(
            database.ConnectionString,
            cacheOptions,
            timeProvider,
            useClientClock: true))
        {
            await upgradedCacheStore.EnsureSchemaAsync(cancellationToken);
            byte[]? persistedBytes = await upgradedCacheStore.GetAsync(_cacheKey, cancellationToken);

            Assert.NotNull(persistedBytes);
            Assert.Equal(_cachePayload, persistedBytes);
        }

        await using (PostgresRateLimitStore upgradedRateLimitStore = new(
            database.ConnectionString,
            timeProvider,
            useClientClock: true))
        {
            await upgradedRateLimitStore.EnsureSchemaAsync(cancellationToken);
            RateLimitAcquireResult secondHit = await upgradedRateLimitStore.TryAcquireFixedWindowAsync(
                _rateLimitPartition,
                permitLimit: 5,
                window: TimeSpan.FromMinutes(10),
                permitCount: 1,
                cancellationToken);

            Assert.True(secondHit.Acquired);
            Assert.Equal(2, secondHit.CurrentCount);
        }

        Guid notificationId = await SeedNotificationStoreAsync(
            database.ConnectionString,
            timeProvider,
            _sessionUserId,
            cancellationToken);

        await VerifyUpgradedStoresAsync(
            database.ConnectionString,
            timeProvider,
            _lockName,
            outboxMessageId,
            idempotencyScopeHash,
            idempotencyRequestHash,
            batchId,
            jobId,
            pendingUploadId,
            notificationId,
            _sessionUserId,
            cancellationToken);

        await VerifyUpgradedMfaAndPasskeyStoresAsync(
            database.ConnectionString,
            timeProvider,
            mfaRecoveryHash,
            mfaCredentialId,
            mfaChallengeHash,
            cancellationToken);

        await UpgradeCompatibilityFeatureFlagChecks.SeedAsync(
            database.ConnectionString,
            timeProvider,
            _fixedNow,
            cancellationToken);
        await UpgradeCompatibilityFeatureFlagChecks.VerifyAsync(
            database.ConnectionString,
            timeProvider,
            cancellationToken);

        await UpgradeCompatibilityPermissionsChecks.SeedAsync(database.ConnectionString, timeProvider, cancellationToken);
        await UpgradeCompatibilityPermissionsChecks.VerifyAsync(database.ConnectionString, timeProvider, cancellationToken);

        await UpgradeCompatibilitySettingsChecks.SeedAsync(database.ConnectionString, timeProvider, cancellationToken);
        await UpgradeCompatibilitySettingsChecks.VerifyAsync(database.ConnectionString, timeProvider, cancellationToken);

        await UpgradeCompatibilityAuditChecks.SeedAsync(database.ConnectionString, timeProvider, cancellationToken);
        await UpgradeCompatibilityAuditChecks.VerifyAsync(database.ConnectionString, timeProvider, cancellationToken);

        await UpgradeCompatibilityMaintenanceChecks.SeedAsync(database.ConnectionString, timeProvider, cancellationToken);
        await UpgradeCompatibilityMaintenanceChecks.VerifyAsync(database.ConnectionString, timeProvider, cancellationToken);

        await UpgradeCompatibilityVectorStoreChecks.SeedAsync(database.ConnectionString, timeProvider, cancellationToken);
        await UpgradeCompatibilityVectorStoreChecks.VerifyAsync(database.ConnectionString, timeProvider, cancellationToken);
    }

    private static PlaygroundDbContext CreateDbContext(string connectionString)
    {
        DbContextOptions<PlaygroundDbContext> options = new DbContextOptionsBuilder<PlaygroundDbContext>()
            .UseNpgsql(connectionString)
            .Options;

        return new PlaygroundDbContext(options);
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }
}
