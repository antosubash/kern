using System.Text.Json;

namespace Kern.Jobs.Workflows;

public sealed class InMemoryWorkflowStore : IWorkflowStore
{
    private const string _tokenPending = "pending";
    private const string _tokenResolved = "resolved";
    private const string _tokenExpired = "expired";
    private const string _tokenCancelled = "cancelled";
    private const string _stepSleep = "sleep";
    private const string _stepWait = "wait";

    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, RunState> _runs = [];
    private readonly Dictionary<(string WorkflowName, string DeduplicationKey), Guid> _dedupIndex = new(DedupKeyComparer.Instance);
    private readonly Dictionary<string, TokenState> _tokens = new(StringComparer.Ordinal);

    public InMemoryWorkflowStore(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    public Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<WorkflowStartResult> CreateRunAsync(WorkflowCreateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (request.DeduplicationKey is not null &&
                _dedupIndex.TryGetValue((request.WorkflowName, request.DeduplicationKey), out Guid existingId))
            {
                return Task.FromResult(new WorkflowStartResult(Created: false, existingId));
            }

            if (_runs.ContainsKey(request.RunId))
            {
                return Task.FromResult(new WorkflowStartResult(Created: false, request.RunId));
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            RunState run = new(request, now);
            _runs.Add(run.RunId, run);

            if (request.DeduplicationKey is not null)
            {
                _dedupIndex[(request.WorkflowName, request.DeduplicationKey)] = run.RunId;
            }

            return Task.FromResult(new WorkflowStartResult(Created: true, run.RunId));
        }
    }

    public Task<LeasedWorkflowRun?> TryAcquireRunLeaseAsync(
        Guid runId,
        string workerId,
        TimeSpan lease,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_runs.TryGetValue(runId, out RunState? run) || IsTerminal(run.Status))
            {
                return Task.FromResult<LeasedWorkflowRun?>(null);
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (run.LeaseUntil is { } leaseUntil && leaseUntil > now)
            {
                return Task.FromResult<LeasedWorkflowRun?>(null);
            }

            Guid leaseToken = Guid.NewGuid();
            DateTimeOffset newLeaseUntil = now + lease;
            run.Status = WorkflowStatus.Running;
            run.LeaseWorkerId = workerId;
            run.LeaseToken = leaseToken;
            run.LeaseUntil = newLeaseUntil;
            run.Version++;
            run.UpdatedAt = now;

            (WorkflowStepRecord[] steps, WorkflowTokenRecord[] tokens) = SnapshotChildren(run);
            return Task.FromResult<LeasedWorkflowRun?>(new LeasedWorkflowRun(
                run.RunId, run.WorkflowName, run.Queue, run.InputJson, run.Version,
                leaseToken, newLeaseUntil, now, steps, tokens));
        }
    }

    public Task<bool> RenewRunLeaseAsync(Guid runId, Guid leaseToken, TimeSpan lease, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lease, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_runs.TryGetValue(runId, out RunState? run) || !IsLeaseHeld(run, leaseToken))
            {
                return Task.FromResult(false);
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            run.LeaseUntil = now + lease;
            run.UpdatedAt = now;
            return Task.FromResult(true);
        }
    }

    public Task<bool> AppendStepAsync(
        Guid runId,
        Guid leaseToken,
        int sequence,
        string stepKey,
        string stepKind,
        string? outputJson,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_runs.TryGetValue(runId, out RunState? run) || !IsLeaseHeld(run, leaseToken))
            {
                return Task.FromResult(false);
            }

            EnsureStepAvailable(run, sequence);
            DateTimeOffset now = _timeProvider.GetUtcNow();
            run.Steps[sequence] = new WorkflowStepRecord(runId, sequence, stepKey, stepKind, outputJson, now);
            run.Version++;
            run.UpdatedAt = now;
            return Task.FromResult(true);
        }
    }

    public Task<WorkflowSleepSuspendResult> SuspendForSleepAsync(
        Guid runId,
        Guid leaseToken,
        int sequence,
        string stepKey,
        TimeSpan? relativeDelay,
        DateTimeOffset? absoluteWakeAt,
        bool stepAlreadyRecorded,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_runs.TryGetValue(runId, out RunState? run) || !IsLeaseHeld(run, leaseToken))
            {
                return Task.FromResult(new WorkflowSleepSuspendResult(LeaseValid: false, WakeAt: default));
            }

            if (relativeDelay.HasValue == absoluteWakeAt.HasValue)
            {
                throw new ArgumentException(
                    "Exactly one of relativeDelay or absoluteWakeAt must be provided.",
                    nameof(relativeDelay));
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            DateTimeOffset wakeAt = absoluteWakeAt?.ToUniversalTime() ?? (now + relativeDelay!.Value);

            if (!stepAlreadyRecorded)
            {
                EnsureStepAvailable(run, sequence);
                string outputJson = JsonSerializer.Serialize(new SleepMarker(wakeAt), KernWorkflowRegistry.SerializerOptions);
                run.Steps[sequence] = new WorkflowStepRecord(runId, sequence, stepKey, _stepSleep, outputJson, now);
            }

            SuspendRun(run, WorkflowStatus.Sleeping, wakeAt, now);
            return Task.FromResult(new WorkflowSleepSuspendResult(LeaseValid: true, wakeAt));
        }
    }

    public Task<WorkflowWaitSuspendResult> SuspendForWaitAsync(
        Guid runId,
        Guid leaseToken,
        int sequence,
        string stepKey,
        string tokenId,
        TimeSpan? timeout,
        bool stepAlreadyRecorded,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_runs.TryGetValue(runId, out RunState? run) || !IsLeaseHeld(run, leaseToken))
            {
                return Task.FromResult(new WorkflowWaitSuspendResult(LeaseValid: false, tokenId, ExpiresAt: null));
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            string effectiveTokenId = tokenId;
            DateTimeOffset? expiresAt;

            if (!stepAlreadyRecorded)
            {
                EnsureStepAvailable(run, sequence);
                if (_tokens.ContainsKey(tokenId))
                {
                    throw new InvalidOperationException($"Workflow wait token '{tokenId}' already exists.");
                }

                expiresAt = timeout is { } t ? now + t : null;
                string outputJson = JsonSerializer.Serialize(new WaitMarker(tokenId), KernWorkflowRegistry.SerializerOptions);
                run.Steps[sequence] = new WorkflowStepRecord(runId, sequence, stepKey, _stepWait, outputJson, now);
                _tokens[tokenId] = new TokenState(tokenId, runId, sequence, stepKey, expiresAt, now);
            }
            else
            {
                if (!_tokens.TryGetValue(tokenId, out TokenState? existingToken))
                {
                    throw new InvalidOperationException(
                        $"Workflow wait token '{tokenId}' missing for run {runId} step {sequence}.");
                }

                effectiveTokenId = existingToken.TokenId;
                expiresAt = existingToken.ExpiresAt;
            }

            SuspendRun(run, WorkflowStatus.Waiting, expiresAt, now);
            return Task.FromResult(new WorkflowWaitSuspendResult(LeaseValid: true, effectiveTokenId, expiresAt));
        }
    }

    public Task<bool> MarkTokenExpiredAsync(
        Guid runId,
        Guid leaseToken,
        string tokenId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_runs.TryGetValue(runId, out RunState? run) || !IsLeaseHeld(run, leaseToken))
            {
                return Task.FromResult(false);
            }

            if (_tokens.TryGetValue(tokenId, out TokenState? token) &&
                token.RunId == runId &&
                string.Equals(token.Status, _tokenPending, StringComparison.Ordinal))
            {
                token.Status = _tokenExpired;
                run.Version++;
                run.UpdatedAt = _timeProvider.GetUtcNow();
            }

            return Task.FromResult(true);
        }
    }

    public Task<bool> CompleteRunAsync(Guid runId, Guid leaseToken, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_runs.TryGetValue(runId, out RunState? run) || !IsLeaseHeld(run, leaseToken))
            {
                return Task.FromResult(false);
            }

            FinishRun(run, WorkflowStatus.Completed, _timeProvider.GetUtcNow());
            return Task.FromResult(true);
        }
    }

    public Task<bool> FailRunPermanentlyAsync(
        Guid runId,
        Guid leaseToken,
        string failureType,
        string failureMessage,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_runs.TryGetValue(runId, out RunState? run) || !IsLeaseHeld(run, leaseToken))
            {
                return Task.FromResult(false);
            }

            run.FailureType = failureType;
            run.FailureMessage = failureMessage;
            FinishRun(run, WorkflowStatus.Failed, _timeProvider.GetUtcNow());
            return Task.FromResult(true);
        }
    }

    public Task<WorkflowFailureOutcome> RecordFailureOrRetryAsync(
        Guid runId,
        Guid leaseToken,
        string failureType,
        string failureMessage,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_runs.TryGetValue(runId, out RunState? run) || !IsLeaseHeld(run, leaseToken))
            {
                return Task.FromResult(new WorkflowFailureOutcome(LeaseValid: false, Terminal: false, FailureCount: 0));
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            run.FailureCount++;
            run.FailureType = failureType;
            run.FailureMessage = failureMessage;

            if (run.FailureCount >= maxAttempts)
            {
                FinishRun(run, WorkflowStatus.Failed, now);
                return Task.FromResult(new WorkflowFailureOutcome(LeaseValid: true, Terminal: true, run.FailureCount));
            }

            SuspendRun(run, WorkflowStatus.Pending, wakeAt: null, now);
            return Task.FromResult(new WorkflowFailureOutcome(LeaseValid: true, Terminal: false, run.FailureCount));
        }
    }

    public Task<WorkflowTokenResolveResult> ResolveTokenAsync(
        string tokenId,
        string payloadJson,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_tokens.TryGetValue(tokenId, out TokenState? token))
            {
                return Task.FromResult(new WorkflowTokenResolveResult(false, null, "Token was not found."));
            }

            if (!_runs.TryGetValue(token.RunId, out RunState? run))
            {
                return Task.FromResult(new WorkflowTokenResolveResult(false, token.RunId, "Workflow run was not found."));
            }

            if (IsTerminal(run.Status))
            {
                return Task.FromResult(new WorkflowTokenResolveResult(false, token.RunId, $"Workflow run is already {run.Status}."));
            }

            if (!string.Equals(token.Status, _tokenPending, StringComparison.Ordinal))
            {
                return Task.FromResult(new WorkflowTokenResolveResult(false, token.RunId, $"Token is already {token.Status}."));
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (token.ExpiresAt is { } expiresAt && expiresAt <= now)
            {
                token.Status = _tokenExpired;
                run.UpdatedAt = now;
                return Task.FromResult(new WorkflowTokenResolveResult(false, token.RunId, "Token has expired."));
            }

            token.Status = _tokenResolved;
            token.PayloadJson = payloadJson;
            token.ResolvedAt = now;

            if (run.Status == WorkflowStatus.Waiting)
            {
                run.Status = WorkflowStatus.Pending;
                run.WakeAt = null;
            }

            run.Version++;
            run.UpdatedAt = now;
            return Task.FromResult(new WorkflowTokenResolveResult(true, token.RunId, null));
        }
    }

    public Task<bool> CancelRunAsync(Guid runId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_runs.TryGetValue(runId, out RunState? run) || IsTerminal(run.Status))
            {
                return Task.FromResult(false);
            }

            FinishRun(run, WorkflowStatus.Cancelled, _timeProvider.GetUtcNow());

            foreach (TokenState token in _tokens.Values)
            {
                if (token.RunId == runId && string.Equals(token.Status, _tokenPending, StringComparison.Ordinal))
                {
                    token.Status = _tokenCancelled;
                }
            }

            return Task.FromResult(true);
        }
    }

    public Task<WorkflowRunDetails?> GetDetailsAsync(Guid runId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_runs.TryGetValue(runId, out RunState? run))
            {
                return Task.FromResult<WorkflowRunDetails?>(null);
            }

            (WorkflowStepRecord[] steps, WorkflowTokenRecord[] tokens) = SnapshotChildren(run);
            return Task.FromResult<WorkflowRunDetails?>(new WorkflowRunDetails(ToSummary(run), steps, tokens));
        }
    }

    public Task<IReadOnlyList<WorkflowRunSummary>> ListRunsAsync(
        WorkflowStatus? status,
        int limit,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            IEnumerable<RunState> query = status is { } filter
                ? _runs.Values.Where(run => run.Status == filter)
                : _runs.Values;

            WorkflowRunSummary[] results =
            [
                .. query
                    .OrderByDescending(static run => run.UpdatedAt)
                    .ThenByDescending(static run => run.CreatedAt)
                    .Take(limit)
                    .Select(ToSummary),
            ];

            return Task.FromResult<IReadOnlyList<WorkflowRunSummary>>(results);
        }
    }

    private (WorkflowStepRecord[] Steps, WorkflowTokenRecord[] Tokens) SnapshotChildren(RunState run)
    {
        WorkflowStepRecord[] steps = [.. run.Steps.Values.OrderBy(static step => step.Sequence)];
        WorkflowTokenRecord[] tokens =
        [
            .. _tokens.Values
                .Where(token => token.RunId == run.RunId)
                .OrderBy(static token => token.Sequence)
                .ThenBy(static token => token.TokenId, StringComparer.Ordinal)
                .Select(ToTokenRecord),
        ];
        return (steps, tokens);
    }

    private static bool IsLeaseHeld(RunState run, Guid leaseToken) =>
        run.Status == WorkflowStatus.Running && run.LeaseToken == leaseToken;

    private static bool IsTerminal(WorkflowStatus status) =>
        status is WorkflowStatus.Completed or WorkflowStatus.Failed or WorkflowStatus.Cancelled;

    private static void EnsureStepAvailable(RunState run, int sequence)
    {
        if (run.Steps.ContainsKey(sequence))
        {
            throw new InvalidOperationException(
                $"Workflow step sequence {sequence} already exists for run {run.RunId}.");
        }
    }

    private static void SuspendRun(RunState run, WorkflowStatus status, DateTimeOffset? wakeAt, DateTimeOffset now)
    {
        run.Status = status;
        run.WakeAt = wakeAt;
        run.LeaseWorkerId = null;
        run.LeaseToken = null;
        run.LeaseUntil = null;
        run.Version++;
        run.UpdatedAt = now;
    }

    private static void FinishRun(RunState run, WorkflowStatus status, DateTimeOffset now)
    {
        run.Status = status;
        run.CompletedAt = now;
        run.WakeAt = null;
        run.LeaseWorkerId = null;
        run.LeaseToken = null;
        run.LeaseUntil = null;
        run.Version++;
        run.UpdatedAt = now;
    }

    private static WorkflowRunSummary ToSummary(RunState run) => new(
        run.RunId, run.WorkflowName, run.Queue, run.Status, run.Version,
        run.CreatedAt, run.UpdatedAt, run.WakeAt, run.CompletedAt, run.FailureType, run.FailureMessage);

    private static WorkflowTokenRecord ToTokenRecord(TokenState token) => new(
        token.TokenId, token.RunId, token.Sequence, token.StepKey, token.Status,
        token.PayloadJson, token.ExpiresAt, token.CreatedAt, token.ResolvedAt);

    private sealed record SleepMarker(DateTimeOffset WakeAt);

    private sealed record WaitMarker(string TokenId);

    private sealed class RunState(WorkflowCreateRequest request, DateTimeOffset now)
    {
        public Guid RunId { get; } = request.RunId;
        public string WorkflowName { get; } = request.WorkflowName;
        public string Queue { get; } = request.Queue;
        public string InputJson { get; } = request.InputJson;
        public WorkflowStatus Status { get; set; } = WorkflowStatus.Pending;
        public int Version { get; set; }
        public int FailureCount { get; set; }
        public string? LeaseWorkerId { get; set; }
        public Guid? LeaseToken { get; set; }
        public DateTimeOffset? LeaseUntil { get; set; }
        public DateTimeOffset? WakeAt { get; set; }
        public DateTimeOffset CreatedAt { get; } = now;
        public DateTimeOffset UpdatedAt { get; set; } = now;
        public DateTimeOffset? CompletedAt { get; set; }
        public string? FailureType { get; set; }
        public string? FailureMessage { get; set; }
        public Dictionary<int, WorkflowStepRecord> Steps { get; } = [];
    }

    private sealed class TokenState(
        string tokenId,
        Guid runId,
        int sequence,
        string stepKey,
        DateTimeOffset? expiresAt,
        DateTimeOffset now)
    {
        public string TokenId { get; } = tokenId;
        public Guid RunId { get; } = runId;
        public int Sequence { get; } = sequence;
        public string StepKey { get; } = stepKey;
        public string Status { get; set; } = _tokenPending;
        public string? PayloadJson { get; set; }
        public DateTimeOffset? ExpiresAt { get; } = expiresAt;
        public DateTimeOffset CreatedAt { get; } = now;
        public DateTimeOffset? ResolvedAt { get; set; }
    }

    private sealed class DedupKeyComparer : IEqualityComparer<(string WorkflowName, string DeduplicationKey)>
    {
        public static readonly DedupKeyComparer Instance = new();

        public bool Equals(
            (string WorkflowName, string DeduplicationKey) x,
            (string WorkflowName, string DeduplicationKey) y) =>
            string.Equals(x.WorkflowName, y.WorkflowName, StringComparison.Ordinal) &&
            string.Equals(x.DeduplicationKey, y.DeduplicationKey, StringComparison.Ordinal);

        public int GetHashCode((string WorkflowName, string DeduplicationKey) obj) =>
            HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.WorkflowName),
                StringComparer.Ordinal.GetHashCode(obj.DeduplicationKey));
    }
}
