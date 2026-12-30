using System.Text.Json;
using Kern.Data.Testing;
using Kern.Jobs.Workflows;
using Microsoft.Extensions.Time.Testing;

namespace Kern.Tests;

public sealed class WorkflowStoreContractTests
{
    private const string _defaultPostgresConnectionString =
        "Host=127.0.0.1;Port=5432;Database=kern;Username=kern;Password=kern";

    private const string _inMemoryStore = "in-memory";
    private const string _postgresStore = "postgres";

    private static readonly DateTimeOffset _fixedNow = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan _defaultLease = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task CreateRun_DeduplicatesByWorkflowNameAndKey(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IWorkflowStore store = harness.Store;

        Guid firstId = Guid.NewGuid();
        Guid otherWorkflowId = Guid.NewGuid();

        WorkflowStartResult first = await store.CreateRunAsync(NewRequest(firstId, "order.process", "order-123"), ct);
        Assert.True(first.Created);
        Assert.Equal(firstId, first.RunId);

        WorkflowStartResult duplicate = await store.CreateRunAsync(NewRequest(Guid.NewGuid(), "order.process", "order-123"), ct);
        Assert.False(duplicate.Created);
        Assert.Equal(firstId, duplicate.RunId);

        WorkflowStartResult otherWorkflow = await store.CreateRunAsync(NewRequest(otherWorkflowId, "order.refund", "order-123"), ct);
        Assert.True(otherWorkflow.Created);
        Assert.Equal(otherWorkflowId, otherWorkflow.RunId);

        WorkflowStartResult nullKey1 = await store.CreateRunAsync(NewRequest(Guid.NewGuid(), "order.process", null), ct);
        WorkflowStartResult nullKey2 = await store.CreateRunAsync(NewRequest(Guid.NewGuid(), "order.process", null), ct);
        Assert.True(nullKey1.Created);
        Assert.True(nullKey2.Created);
        Assert.NotEqual(nullKey1.RunId, nullKey2.RunId);

        WorkflowRunDetails details = await RequireDetailsAsync(store, firstId, ct);
        Assert.Equal(WorkflowStatus.Pending, details.Run.Status);
        Assert.Equal("order.process", details.Run.WorkflowName);
        Assert.Empty(details.Steps);
        Assert.Empty(details.Tokens);
        Assert.Null(await store.GetDetailsAsync(Guid.NewGuid(), ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task TryAcquireRunLease_EnforcesExclusivityAndReclaimsAfterExpiry(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IWorkflowStore store = harness.Store;

        Guid runId = await CreatePendingRunAsync(store, "lease.test", ct);
        LeasedWorkflowRun leaseA = await RequireLeaseAsync(store, runId, "node-a", ct);
        Assert.Equal(runId, leaseA.RunId);
        Assert.Equal(1, leaseA.Version);
        Assert.Equal(_fixedNow + _defaultLease, leaseA.LeaseUntil);

        WorkflowRunDetails running = await RequireDetailsAsync(store, runId, ct);
        Assert.Equal(WorkflowStatus.Running, running.Run.Status);
        Assert.Equal(1, running.Run.Version);

        Assert.Null(await store.TryAcquireRunLeaseAsync(runId, "node-b", _defaultLease, ct));
        harness.TimeProvider.Advance(TimeSpan.FromSeconds(29));
        Assert.Null(await store.TryAcquireRunLeaseAsync(runId, "node-b", _defaultLease, ct));

        harness.TimeProvider.Advance(TimeSpan.FromSeconds(2));
        LeasedWorkflowRun leaseB = await RequireLeaseAsync(store, runId, "node-b", ct);
        Assert.NotEqual(leaseA.LeaseToken, leaseB.LeaseToken);
        Assert.Equal(2, leaseB.Version);

        WorkflowRunDetails reclaimed = await RequireDetailsAsync(store, runId, ct);
        Assert.Equal(WorkflowStatus.Running, reclaimed.Run.Status);
        Assert.Equal(2, reclaimed.Run.Version);
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task StaleLeaseToken_RejectedOnEveryFencedMutation(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IWorkflowStore store = harness.Store;

        Guid runId = await CreatePendingRunAsync(store, "fencing.test", ct);
        LeasedWorkflowRun leaseA = await RequireLeaseAsync(store, runId, "node-a", ct);

        harness.TimeProvider.Advance(TimeSpan.FromSeconds(31));
        LeasedWorkflowRun leaseB = await RequireLeaseAsync(store, runId, "node-b", ct);
        Assert.NotEqual(leaseA.LeaseToken, leaseB.LeaseToken);

        Guid stale = leaseA.LeaseToken;

        Assert.False(await store.RenewRunLeaseAsync(runId, stale, _defaultLease, ct));
        Assert.False(await store.AppendStepAsync(runId, stale, 0, "stale.step", "do", "{\"x\":1}", ct));
        Assert.False((await store.SuspendForSleepAsync(runId, stale, 0, "stale.sleep", TimeSpan.FromSeconds(10), null, false, ct)).LeaseValid);
        Assert.False((await store.SuspendForWaitAsync(runId, stale, 0, "stale.wait", "stale-tok-1", TimeSpan.FromSeconds(10), false, ct)).LeaseValid);
        Assert.False(await store.MarkTokenExpiredAsync(runId, stale, "stale-tok-1", ct));
        Assert.False(await store.CompleteRunAsync(runId, stale, ct));
        Assert.False(await store.FailRunPermanentlyAsync(runId, stale, "StaleError", "should not apply", ct));

        WorkflowFailureOutcome retry = await store.RecordFailureOrRetryAsync(runId, stale, "StaleError", "should not apply", 3, ct);
        Assert.False(retry.LeaseValid);
        Assert.False(retry.Terminal);
        Assert.Equal(0, retry.FailureCount);

        WorkflowRunDetails details = await RequireDetailsAsync(store, runId, ct);
        Assert.Equal(WorkflowStatus.Running, details.Run.Status);
        Assert.Empty(details.Steps);
        Assert.Empty(details.Tokens);
        Assert.Null(details.Run.CompletedAt);
        Assert.Null(details.Run.FailureType);
        Assert.Null(details.Run.FailureMessage);

        Assert.True(await store.CompleteRunAsync(runId, leaseB.LeaseToken, ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task AppendStep_PersistsOrderedJournalAndIncrementsVersion(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IWorkflowStore store = harness.Store;

        Guid runId = await CreatePendingRunAsync(store, "journal.test", ct);
        LeasedWorkflowRun lease = await RequireLeaseAsync(store, runId, "node-a", ct);

        Assert.True(await store.AppendStepAsync(runId, lease.LeaseToken, 0, "step.void", "do", null, ct));
        Assert.Equal(lease.Version + 1, (await RequireDetailsAsync(store, runId, ct)).Run.Version);

        harness.TimeProvider.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await store.AppendStepAsync(runId, lease.LeaseToken, 2, "step.third", "do", "{\"value\":42,\"ok\":true}", ct));

        harness.TimeProvider.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await store.AppendStepAsync(runId, lease.LeaseToken, 1, "step.second", "do", "{\"name\":\"kern\"}", ct));

        WorkflowRunDetails details = await RequireDetailsAsync(store, runId, ct);
        Assert.Equal(lease.Version + 3, details.Run.Version);
        AssertSequences(details.Steps, 0, 1, 2);

        Assert.Equal("step.void", details.Steps[0].StepKey);
        Assert.Equal("do", details.Steps[0].StepKind);
        Assert.Null(details.Steps[0].OutputJson);

        string? secondOutput = details.Steps[1].OutputJson;
        Assert.Equal("step.second", details.Steps[1].StepKey);
        Assert.NotNull(secondOutput);
        Assert.Equal("kern", GetJsonStringProperty(secondOutput, "name"));

        string? thirdOutput = details.Steps[2].OutputJson;
        Assert.Equal("step.third", details.Steps[2].StepKey);
        Assert.NotNull(thirdOutput);
        Assert.Equal(42, GetJsonIntProperty(thirdOutput, "value"));
        Assert.True(GetJsonBooleanProperty(thirdOutput, "ok"));

        harness.TimeProvider.Advance(TimeSpan.FromSeconds(35));
        LeasedWorkflowRun reacquired = await RequireLeaseAsync(store, runId, "node-b", ct);
        AssertSequences(reacquired.Steps, 0, 1, 2);
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task SuspendForSleep_RelativeAndAbsolute_SetsSleepingAndWakeAt(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IWorkflowStore store = harness.Store;

        Guid runId = await CreatePendingRunAsync(store, "sleep.test", ct);
        LeasedWorkflowRun lease1 = await RequireLeaseAsync(store, runId, "node-a", ct);

        TimeSpan relativeDelay = TimeSpan.FromMinutes(5);
        WorkflowSleepSuspendResult relative = await store.SuspendForSleepAsync(
            runId, lease1.LeaseToken, 0, "sleep.rel", relativeDelay, null, stepAlreadyRecorded: false, ct);
        Assert.True(relative.LeaseValid);
        Assert.Equal(_fixedNow + relativeDelay, relative.WakeAt);

        WorkflowRunDetails afterRelative = await RequireDetailsAsync(store, runId, ct);
        Assert.Equal(WorkflowStatus.Sleeping, afterRelative.Run.Status);
        Assert.Equal(_fixedNow + relativeDelay, afterRelative.Run.WakeAt);
        WorkflowStepRecord sleepStep = Assert.Single(afterRelative.Steps);
        Assert.Equal(0, sleepStep.Sequence);
        Assert.Equal("sleep.rel", sleepStep.StepKey);
        Assert.Equal("sleep", sleepStep.StepKind);

        LeasedWorkflowRun lease2 = await RequireLeaseAsync(store, runId, "node-b", ct);
        DateTimeOffset absoluteWakeAt = _fixedNow + TimeSpan.FromHours(1);
        WorkflowSleepSuspendResult absolute = await store.SuspendForSleepAsync(
            runId, lease2.LeaseToken, 0, "sleep.rel", null, absoluteWakeAt, stepAlreadyRecorded: true, ct);
        Assert.True(absolute.LeaseValid);
        Assert.Equal(absoluteWakeAt, absolute.WakeAt);

        WorkflowRunDetails afterAbsolute = await RequireDetailsAsync(store, runId, ct);
        Assert.Equal(WorkflowStatus.Sleeping, afterAbsolute.Run.Status);
        Assert.Equal(absoluteWakeAt, afterAbsolute.Run.WakeAt);
        Assert.Single(afterAbsolute.Steps);
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task SuspendForWait_CreatesPendingTokenAndResolvesAtomically(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IWorkflowStore store = harness.Store;

        Guid runId = await CreatePendingRunAsync(store, "wait.test", ct);
        LeasedWorkflowRun lease = await RequireLeaseAsync(store, runId, "node-a", ct);

        const string tokenId = "tok-approval-1";
        TimeSpan timeout = TimeSpan.FromMinutes(10);
        DateTimeOffset expectedExpiry = _fixedNow + timeout;

        WorkflowWaitSuspendResult wait = await store.SuspendForWaitAsync(
            runId, lease.LeaseToken, 0, "wait.approval", tokenId, timeout, stepAlreadyRecorded: false, ct);
        Assert.True(wait.LeaseValid);
        Assert.Equal(tokenId, wait.TokenId);
        Assert.Equal(expectedExpiry, wait.ExpiresAt);

        WorkflowRunDetails waiting = await RequireDetailsAsync(store, runId, ct);
        Assert.Equal(WorkflowStatus.Waiting, waiting.Run.Status);
        Assert.Equal(expectedExpiry, waiting.Run.WakeAt);
        WorkflowTokenRecord pendingToken = Assert.Single(waiting.Tokens);
        Assert.Equal(tokenId, pendingToken.TokenId);
        Assert.Equal("pending", pendingToken.Status);
        Assert.Equal(expectedExpiry, pendingToken.ExpiresAt);
        Assert.Null(pendingToken.PayloadJson);
        Assert.Null(pendingToken.ResolvedAt);

        harness.TimeProvider.Advance(TimeSpan.FromMinutes(2));
        WorkflowTokenResolveResult resolved = await store.ResolveTokenAsync(tokenId, "{\"approved\":true}", ct);
        Assert.True(resolved.Resolved);
        Assert.Equal(runId, resolved.RunId);
        Assert.Null(resolved.FailureReason);

        WorkflowRunDetails woken = await RequireDetailsAsync(store, runId, ct);
        Assert.Equal(WorkflowStatus.Pending, woken.Run.Status);
        Assert.Null(woken.Run.WakeAt);
        WorkflowTokenRecord resolvedToken = Assert.Single(woken.Tokens);
        Assert.Equal("resolved", resolvedToken.Status);
        Assert.Equal(_fixedNow + TimeSpan.FromMinutes(2), resolvedToken.ResolvedAt);
        Assert.NotNull(resolvedToken.PayloadJson);
        Assert.True(GetJsonBooleanProperty(resolvedToken.PayloadJson, "approved"));

        WorkflowTokenResolveResult doubleResolve = await store.ResolveTokenAsync(tokenId, "{\"approved\":false}", ct);
        Assert.False(doubleResolve.Resolved);
        Assert.Equal(runId, doubleResolve.RunId);
        Assert.False(string.IsNullOrWhiteSpace(doubleResolve.FailureReason));

        WorkflowRunDetails afterDouble = await RequireDetailsAsync(store, runId, ct);
        string? retainedPayload = afterDouble.Tokens[0].PayloadJson;
        Assert.NotNull(retainedPayload);
        Assert.True(GetJsonBooleanProperty(retainedPayload, "approved"));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task ResolveToken_RejectsUnknownExpiredAndCancelledTokens(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IWorkflowStore store = harness.Store;

        WorkflowTokenResolveResult unknown = await store.ResolveTokenAsync("tok-missing", "{}", ct);
        Assert.False(unknown.Resolved);
        Assert.Null(unknown.RunId);
        Assert.NotNull(unknown.FailureReason);
        Assert.Contains("not found", unknown.FailureReason, StringComparison.OrdinalIgnoreCase);

        Guid expiringRunId = await CreatePendingRunAsync(store, "wait.expire", ct);
        LeasedWorkflowRun expiringLease = await RequireLeaseAsync(store, expiringRunId, "node-a", ct);
        _ = await store.SuspendForWaitAsync(expiringRunId, expiringLease.LeaseToken, 0, "wait.expire", "tok-exp", _defaultLease, false, ct);

        harness.TimeProvider.Advance(TimeSpan.FromSeconds(31));
        WorkflowTokenResolveResult expired = await store.ResolveTokenAsync("tok-exp", "{\"late\":true}", ct);
        Assert.False(expired.Resolved);
        Assert.Equal(expiringRunId, expired.RunId);
        Assert.False(string.IsNullOrWhiteSpace(expired.FailureReason));

        WorkflowRunDetails expiredDetails = await RequireDetailsAsync(store, expiringRunId, ct);
        Assert.Equal("expired", Assert.Single(expiredDetails.Tokens).Status);
        Assert.Null(expiredDetails.Tokens[0].PayloadJson);

        Guid cancelledRunId = await CreatePendingRunAsync(store, "wait.cancel", ct);
        LeasedWorkflowRun cancelledLease = await RequireLeaseAsync(store, cancelledRunId, "node-a", ct);
        _ = await store.SuspendForWaitAsync(cancelledRunId, cancelledLease.LeaseToken, 0, "wait.cancel", "tok-cancel", TimeSpan.FromMinutes(5), false, ct);
        Assert.True(await store.CancelRunAsync(cancelledRunId, ct));

        WorkflowTokenResolveResult cancelled = await store.ResolveTokenAsync("tok-cancel", "{\"ok\":true}", ct);
        Assert.False(cancelled.Resolved);
        Assert.Equal(cancelledRunId, cancelled.RunId);
        Assert.False(string.IsNullOrWhiteSpace(cancelled.FailureReason));

        WorkflowRunDetails cancelledDetails = await RequireDetailsAsync(store, cancelledRunId, ct);
        Assert.Equal("cancelled", Assert.Single(cancelledDetails.Tokens).Status);
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task RecordFailureOrRetry_RetriesUntilMaxAttemptsThenFails(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IWorkflowStore store = harness.Store;

        Guid runId = await CreatePendingRunAsync(store, "retry.test", ct, maxAttempts: 2);
        LeasedWorkflowRun lease1 = await RequireLeaseAsync(store, runId, "node-a", ct);

        WorkflowFailureOutcome first = await store.RecordFailureOrRetryAsync(runId, lease1.LeaseToken, "TimeoutException", "first blip", 2, ct);
        Assert.True(first.LeaseValid);
        Assert.False(first.Terminal);
        Assert.Equal(1, first.FailureCount);

        WorkflowRunDetails afterFirst = await RequireDetailsAsync(store, runId, ct);
        Assert.Equal(WorkflowStatus.Pending, afterFirst.Run.Status);
        Assert.Null(afterFirst.Run.CompletedAt);
        Assert.Equal("TimeoutException", afterFirst.Run.FailureType);
        Assert.Equal("first blip", afterFirst.Run.FailureMessage);
        Assert.False(await store.CompleteRunAsync(runId, lease1.LeaseToken, ct));

        LeasedWorkflowRun lease2 = await RequireLeaseAsync(store, runId, "node-b", ct);
        Assert.NotEqual(lease1.LeaseToken, lease2.LeaseToken);

        WorkflowFailureOutcome second = await store.RecordFailureOrRetryAsync(runId, lease2.LeaseToken, "InvalidOperationException", "fatal error", 2, ct);
        Assert.True(second.LeaseValid);
        Assert.True(second.Terminal);
        Assert.Equal(2, second.FailureCount);

        WorkflowRunDetails afterSecond = await RequireDetailsAsync(store, runId, ct);
        Assert.Equal(WorkflowStatus.Failed, afterSecond.Run.Status);
        Assert.NotNull(afterSecond.Run.CompletedAt);
        Assert.Equal("InvalidOperationException", afterSecond.Run.FailureType);
        Assert.Equal("fatal error", afterSecond.Run.FailureMessage);
        Assert.Null(await store.TryAcquireRunLeaseAsync(runId, "node-c", _defaultLease, ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task CancelRun_ClearsLeaseMarksPendingTokensCancelledAndIsIdempotent(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IWorkflowStore store = harness.Store;

        Guid runId = await CreatePendingRunAsync(store, "cancel.test", ct);

        LeasedWorkflowRun lease1 = await RequireLeaseAsync(store, runId, "node-a", ct);
        _ = await store.SuspendForWaitAsync(runId, lease1.LeaseToken, 0, "wait.first", "tok-cancel-a", TimeSpan.FromMinutes(5), false, ct);
        Assert.True((await store.ResolveTokenAsync("tok-cancel-a", "{\"done\":true}", ct)).Resolved);

        LeasedWorkflowRun lease2 = await RequireLeaseAsync(store, runId, "node-a", ct);
        _ = await store.SuspendForWaitAsync(runId, lease2.LeaseToken, 1, "wait.second", "tok-cancel-b", TimeSpan.FromMinutes(5), false, ct);

        LeasedWorkflowRun lease3 = await RequireLeaseAsync(store, runId, "node-b", ct);
        Assert.True(await store.CancelRunAsync(runId, ct));

        WorkflowRunDetails details = await RequireDetailsAsync(store, runId, ct);
        Assert.Equal(WorkflowStatus.Cancelled, details.Run.Status);
        Assert.NotNull(details.Run.CompletedAt);
        Assert.Null(details.Run.WakeAt);

        WorkflowTokenRecord firstToken = details.Tokens.Single(static t => string.Equals(t.TokenId, "tok-cancel-a", StringComparison.Ordinal));
        WorkflowTokenRecord secondToken = details.Tokens.Single(static t => string.Equals(t.TokenId, "tok-cancel-b", StringComparison.Ordinal));
        Assert.Equal("resolved", firstToken.Status);
        Assert.Equal("cancelled", secondToken.Status);

        Assert.False(await store.RenewRunLeaseAsync(runId, lease3.LeaseToken, _defaultLease, ct));
        Assert.False(await store.CompleteRunAsync(runId, lease3.LeaseToken, ct));
        Assert.False(await store.CancelRunAsync(runId, ct));
        Assert.False(await store.CancelRunAsync(Guid.NewGuid(), ct));
        Assert.Null(await store.TryAcquireRunLeaseAsync(runId, "node-c", _defaultLease, ct));
    }

    [Theory]
    [InlineData(_inMemoryStore)]
    [InlineData(_postgresStore)]
    public async Task ListRuns_FiltersByStatusOrdersNewestFirstAndRespectsLimit(string storeKind)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using StoreHarness harness = await CreateStoreAsync(storeKind, ct);
        IWorkflowStore store = harness.Store;

        Guid run1 = await CreatePendingRunAsync(store, "list.test", ct);
        harness.TimeProvider.Advance(TimeSpan.FromSeconds(1));

        Guid run2 = await CreatePendingRunAsync(store, "list.test", ct);
        harness.TimeProvider.Advance(TimeSpan.FromSeconds(1));

        Guid run3 = await CreatePendingRunAsync(store, "list.test", ct);
        LeasedWorkflowRun lease3 = await RequireLeaseAsync(store, run3, "node-a", ct);
        harness.TimeProvider.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await store.CompleteRunAsync(run3, lease3.LeaseToken, ct));
        harness.TimeProvider.Advance(TimeSpan.FromSeconds(1));

        Guid run4 = await CreatePendingRunAsync(store, "list.test", ct);

        AssertRunIds(await store.ListRunsAsync(null, 10, ct), run4, run3, run2, run1);
        AssertRunIds(await store.ListRunsAsync(null, 2, ct), run4, run3);
        AssertRunIds(await store.ListRunsAsync(WorkflowStatus.Pending, 10, ct), run4, run2, run1);
        AssertRunIds(await store.ListRunsAsync(WorkflowStatus.Pending, 2, ct), run4, run2);
        AssertRunIds(await store.ListRunsAsync(WorkflowStatus.Completed, 10, ct), run3);
        Assert.Empty(await store.ListRunsAsync(WorkflowStatus.Failed, 10, ct));
        Assert.Empty(await store.ListRunsAsync(null, 0, ct));
    }

    private static WorkflowCreateRequest NewRequest(Guid runId, string workflowName, string? dedupKey, int maxAttempts = 3) =>
        new(runId, workflowName, "default", "{\"orderId\":1}", maxAttempts, dedupKey);

    private static async Task<Guid> CreatePendingRunAsync(
        IWorkflowStore store, string workflowName, CancellationToken ct, int maxAttempts = 3)
    {
        WorkflowStartResult created = await store.CreateRunAsync(NewRequest(Guid.NewGuid(), workflowName, null, maxAttempts), ct);
        Assert.True(created.Created);
        return created.RunId;
    }

    private static async Task<LeasedWorkflowRun> RequireLeaseAsync(
        IWorkflowStore store, Guid runId, string workerId, CancellationToken ct)
    {
        LeasedWorkflowRun? leased = await store.TryAcquireRunLeaseAsync(runId, workerId, _defaultLease, ct);
        Assert.NotNull(leased);
        return leased;
    }

    private static async Task<WorkflowRunDetails> RequireDetailsAsync(IWorkflowStore store, Guid runId, CancellationToken ct)
    {
        WorkflowRunDetails? details = await store.GetDetailsAsync(runId, ct);
        Assert.NotNull(details);
        return details;
    }

    private static async Task<StoreHarness> CreateStoreAsync(string storeKind, CancellationToken ct)
    {
        FakeTimeProvider timeProvider = new(_fixedNow);

        if (string.Equals(storeKind, _inMemoryStore, StringComparison.Ordinal))
        {
            InMemoryWorkflowStore inMemory = new(timeProvider);
            await inMemory.EnsureSchemaAsync(ct);
            return new StoreHarness(inMemory, timeProvider, null, null);
        }

        if (string.Equals(storeKind, _postgresStore, StringComparison.Ordinal))
        {
            KernPostgresTestDatabase database = await KernPostgresTestDatabase.CreateAsync(GetAdminConnectionString(), cancellationToken: ct);
            PostgresWorkflowStore postgres = new(database.ConnectionString, timeProvider, useClientClock: true);
            await postgres.EnsureSchemaAsync(ct);
            await postgres.EnsureSchemaAsync(ct);
            return new StoreHarness(postgres, timeProvider, postgres, database);
        }

        throw new ArgumentOutOfRangeException(nameof(storeKind), storeKind, "Unknown workflow store kind.");
    }

    private static void AssertSequences(IReadOnlyList<WorkflowStepRecord> steps, params int[] expected) =>
        Assert.Equal(expected, steps.Select(static step => step.Sequence));

    private static void AssertRunIds(IReadOnlyList<WorkflowRunSummary> runs, params Guid[] expected) =>
        Assert.Equal(expected, runs.Select(static run => run.RunId));

    private static int GetJsonIntProperty(string json, string propertyName)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty(propertyName).GetInt32();
    }

    private static string? GetJsonStringProperty(string json, string propertyName)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty(propertyName).GetString();
    }

    private static bool GetJsonBooleanProperty(string json, string propertyName)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty(propertyName).GetBoolean();
    }

    private static string GetAdminConnectionString()
    {
        string? configured = Environment.GetEnvironmentVariable("KERN_TEST_POSTGRES_URL");
        return string.IsNullOrWhiteSpace(configured) ? _defaultPostgresConnectionString : configured;
    }

    private sealed class StoreHarness(
        IWorkflowStore store,
        FakeTimeProvider timeProvider,
        IAsyncDisposable? storeDisposable,
        IAsyncDisposable? databaseDisposable) : IAsyncDisposable
    {
        public IWorkflowStore Store { get; } = store;

        public FakeTimeProvider TimeProvider { get; } = timeProvider;

        public async ValueTask DisposeAsync()
        {
            if (storeDisposable is not null)
            {
                await storeDisposable.DisposeAsync();
            }

            if (databaseDisposable is not null)
            {
                await databaseDisposable.DisposeAsync();
            }
        }
    }
}
