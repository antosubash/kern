using System.Security.Cryptography;
using System.Text.Json;

namespace Kern.Jobs.Workflows;

public sealed class WorkflowRun
{
    private const string _stepKindDo = "do";
    private const string _stepKindStep = "step";
    private const string _stepKindSleep = "sleep";
    private const string _stepKindWait = "wait";

    private const string _tokenStatusPending = "pending";
    private const string _tokenStatusResolved = "resolved";
    private const string _tokenStatusExpired = "expired";

    private readonly Guid _leaseToken;
    private readonly IWorkflowStore _store;
    private readonly List<WorkflowStepRecord> _steps;
    private readonly Dictionary<string, WorkflowTokenRecord> _tokensById;
    private int _nextSequence;

    internal WorkflowRun(LeasedWorkflowRun leased, IWorkflowStore store)
    {
        ArgumentNullException.ThrowIfNull(leased);
        ArgumentNullException.ThrowIfNull(store);

        RunId = leased.RunId;
        Version = leased.Version;
        StoreNow = leased.StoreNow;
        _leaseToken = leased.LeaseToken;
        _store = store;

        _steps = [.. leased.Steps.OrderBy(static step => step.Sequence)];
        _tokensById = new Dictionary<string, WorkflowTokenRecord>(StringComparer.Ordinal);
        foreach (WorkflowTokenRecord token in leased.Tokens)
        {
            _tokensById[token.TokenId] = token;
        }
    }

    public Guid RunId { get; }

    public int Version { get; }

    public DateTimeOffset StoreNow { get; }

    public async Task DoAsync(
        string stepName,
        Func<CancellationToken, Task> action,
        CancellationToken cancellationToken = default)
    {
        ValidateStepName(stepName);
        ArgumentNullException.ThrowIfNull(action);

        int sequence = _nextSequence;
        if (sequence < _steps.Count)
        {
            ValidateReplay(sequence, _steps[sequence], stepName, _stepKindDo);
            _nextSequence++;
            return;
        }

        await action(cancellationToken);

        bool appended = await _store.AppendStepAsync(
            RunId,
            _leaseToken,
            sequence,
            stepName,
            _stepKindDo,
            outputJson: null,
            cancellationToken);

        if (!appended)
        {
            throw new WorkflowLeaseLostException(RunId);
        }

        _nextSequence++;
    }

    public async Task<TResult> StepAsync<TResult>(
        string stepName,
        Func<CancellationToken, Task<TResult>> action,
        CancellationToken cancellationToken = default)
    {
        ValidateStepName(stepName);
        ArgumentNullException.ThrowIfNull(action);

        int sequence = _nextSequence;
        if (sequence < _steps.Count)
        {
            WorkflowStepRecord existing = _steps[sequence];
            ValidateReplay(sequence, existing, stepName, _stepKindStep);

            if (existing.OutputJson is null)
            {
                throw new JsonException($"Workflow step '{stepName}' output JSON is missing.");
            }

            TResult? cached = JsonSerializer.Deserialize<TResult>(
                existing.OutputJson,
                KernWorkflowRegistry.SerializerOptions);

            if (cached is null && !string.Equals(existing.OutputJson.Trim(), "null", StringComparison.Ordinal))
            {
                throw new JsonException($"Workflow step '{stepName}' output deserialized to null.");
            }

            _nextSequence++;
            return cached!;
        }

        TResult result = await action(cancellationToken);
        string outputJson = JsonSerializer.Serialize(result, KernWorkflowRegistry.SerializerOptions);

        bool appended = await _store.AppendStepAsync(
            RunId,
            _leaseToken,
            sequence,
            stepName,
            _stepKindStep,
            outputJson,
            cancellationToken);

        if (!appended)
        {
            throw new WorkflowLeaseLostException(RunId);
        }

        _nextSequence++;
        return result;
    }

    public async Task SleepAsync(
        string stepName,
        TimeSpan duration,
        CancellationToken cancellationToken = default)
    {
        ValidateStepName(stepName);
        ArgumentOutOfRangeException.ThrowIfLessThan(duration, TimeSpan.Zero);

        int sequence = _nextSequence;
        if (sequence < _steps.Count)
        {
            await ReplaySleepAsync(sequence, stepName, _steps[sequence], cancellationToken);
            return;
        }

        if (duration == TimeSpan.Zero)
        {
            await RecordCompletedSleepAsync(sequence, stepName, StoreNow, cancellationToken);
            return;
        }

        WorkflowSleepSuspendResult suspended = await _store.SuspendForSleepAsync(
            RunId,
            _leaseToken,
            sequence,
            stepName,
            relativeDelay: duration,
            absoluteWakeAt: null,
            stepAlreadyRecorded: false,
            cancellationToken);

        if (!suspended.LeaseValid)
        {
            throw new WorkflowLeaseLostException(RunId);
        }

        throw new WorkflowSuspendedException(suspended.WakeAt, $"wf-sleep:{RunId:N}:{sequence}", duration);
    }

    public async Task SleepUntilAsync(
        string stepName,
        DateTimeOffset wakeAt,
        CancellationToken cancellationToken = default)
    {
        ValidateStepName(stepName);
        DateTimeOffset utcWake = wakeAt.ToUniversalTime();

        int sequence = _nextSequence;
        if (sequence < _steps.Count)
        {
            await ReplaySleepAsync(sequence, stepName, _steps[sequence], cancellationToken);
            return;
        }

        if (utcWake <= StoreNow)
        {
            await RecordCompletedSleepAsync(sequence, stepName, utcWake, cancellationToken);
            return;
        }

        WorkflowSleepSuspendResult suspended = await _store.SuspendForSleepAsync(
            RunId,
            _leaseToken,
            sequence,
            stepName,
            relativeDelay: null,
            absoluteWakeAt: utcWake,
            stepAlreadyRecorded: false,
            cancellationToken);

        if (!suspended.LeaseValid)
        {
            throw new WorkflowLeaseLostException(RunId);
        }

        TimeSpan delay = suspended.WakeAt > StoreNow ? suspended.WakeAt - StoreNow : TimeSpan.Zero;
        throw new WorkflowSuspendedException(suspended.WakeAt, $"wf-sleep:{RunId:N}:{sequence}", delay);
    }

    public async Task<TPayload> WaitForAsync<TPayload>(
        string stepName,
        WorkflowWaitOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ValidateStepName(stepName);

        if (options?.Timeout is { } timeout && timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "Wait timeout must be greater than zero when specified.");
        }

        if (options?.TokenId is { } customTokenId && !KernJobsValidator.IsValidTokenId(customTokenId))
        {
            throw new ArgumentException(
                "TokenId must match '^[a-zA-Z0-9._-]{16,128}$'.",
                nameof(options));
        }

        int sequence = _nextSequence;
        if (sequence < _steps.Count)
        {
            return await ReplayWaitAsync<TPayload>(sequence, stepName, _steps[sequence], cancellationToken);
        }

        string tokenId = options?.TokenId ?? RandomNumberGenerator.GetHexString(32, lowercase: true);

        WorkflowWaitSuspendResult suspended = await _store.SuspendForWaitAsync(
            RunId,
            _leaseToken,
            sequence,
            stepName,
            tokenId,
            options?.Timeout,
            stepAlreadyRecorded: false,
            cancellationToken);

        if (!suspended.LeaseValid)
        {
            throw new WorkflowLeaseLostException(RunId);
        }

        if (options?.OnTokenCreated is not null)
        {
            await options.OnTokenCreated(suspended.TokenId, cancellationToken);
        }

        TimeSpan? delay = options?.Timeout;
        string? dedupKey = delay is not null ? $"wf-timeout:{RunId:N}:{sequence}" : null;
        throw new WorkflowSuspendedException(suspended.ExpiresAt, dedupKey, delay);
    }

    private async Task RecordCompletedSleepAsync(
        int sequence,
        string stepName,
        DateTimeOffset wakeAt,
        CancellationToken cancellationToken)
    {
        string outputJson = JsonSerializer.Serialize(new SleepMarker(wakeAt), KernWorkflowRegistry.SerializerOptions);

        bool appended = await _store.AppendStepAsync(
            RunId,
            _leaseToken,
            sequence,
            stepName,
            _stepKindSleep,
            outputJson,
            cancellationToken);

        if (!appended)
        {
            throw new WorkflowLeaseLostException(RunId);
        }

        _nextSequence++;
    }

    private async Task ReplaySleepAsync(
        int sequence,
        string stepName,
        WorkflowStepRecord existing,
        CancellationToken cancellationToken)
    {
        ValidateReplay(sequence, existing, stepName, _stepKindSleep);

        if (existing.OutputJson is null)
        {
            throw new JsonException($"Workflow sleep step '{stepName}' metadata is missing.");
        }

        SleepMarker? marker = JsonSerializer.Deserialize<SleepMarker>(
            existing.OutputJson,
            KernWorkflowRegistry.SerializerOptions);

        if (marker is null)
        {
            throw new JsonException($"Workflow sleep step '{stepName}' metadata deserialized to null.");
        }

        DateTimeOffset wakeAt = marker.WakeAt.ToUniversalTime();
        if (wakeAt <= StoreNow)
        {
            _nextSequence++;
            return;
        }

        WorkflowSleepSuspendResult suspended = await _store.SuspendForSleepAsync(
            RunId,
            _leaseToken,
            sequence,
            stepName,
            relativeDelay: null,
            absoluteWakeAt: wakeAt,
            stepAlreadyRecorded: true,
            cancellationToken);

        if (!suspended.LeaseValid)
        {
            throw new WorkflowLeaseLostException(RunId);
        }

        TimeSpan remainingDelay = suspended.WakeAt > StoreNow ? suspended.WakeAt - StoreNow : TimeSpan.Zero;
        throw new WorkflowSuspendedException(suspended.WakeAt, $"wf-sleep:{RunId:N}:{sequence}", remainingDelay);
    }

    private async Task<TPayload> ReplayWaitAsync<TPayload>(
        int sequence,
        string stepName,
        WorkflowStepRecord existing,
        CancellationToken cancellationToken)
    {
        ValidateReplay(sequence, existing, stepName, _stepKindWait);

        if (existing.OutputJson is null)
        {
            throw new JsonException($"Workflow wait step '{stepName}' metadata is missing.");
        }

        WaitMarker? marker = JsonSerializer.Deserialize<WaitMarker>(
            existing.OutputJson,
            KernWorkflowRegistry.SerializerOptions);

        if (marker is null || string.IsNullOrEmpty(marker.TokenId))
        {
            throw new JsonException($"Workflow wait step '{stepName}' token reference is missing.");
        }

        if (!_tokensById.TryGetValue(marker.TokenId, out WorkflowTokenRecord? token))
        {
            throw new InvalidOperationException(
                $"Workflow wait token '{marker.TokenId}' missing for run {RunId} step {sequence}.");
        }

        if (string.Equals(token.Status, _tokenStatusResolved, StringComparison.Ordinal))
        {
            if (token.PayloadJson is null)
            {
                throw new JsonException($"Workflow wait token '{token.TokenId}' payload JSON is missing.");
            }

            TPayload? payload = JsonSerializer.Deserialize<TPayload>(
                token.PayloadJson,
                KernWorkflowRegistry.SerializerOptions);

            if (payload is null && !string.Equals(token.PayloadJson.Trim(), "null", StringComparison.Ordinal))
            {
                throw new JsonException($"Workflow wait token '{token.TokenId}' payload deserialized to null.");
            }

            _nextSequence++;
            return payload!;
        }

        if (string.Equals(token.Status, _tokenStatusExpired, StringComparison.Ordinal))
        {
            _nextSequence++;
            throw new WorkflowTokenTimeoutException(stepName, token.TokenId);
        }

        if (string.Equals(token.Status, _tokenStatusPending, StringComparison.Ordinal))
        {
            if (token.ExpiresAt is { } expiresAt && expiresAt <= StoreNow)
            {
                bool expired = await _store.MarkTokenExpiredAsync(
                    RunId,
                    _leaseToken,
                    token.TokenId,
                    cancellationToken);

                if (!expired)
                {
                    throw new WorkflowLeaseLostException(RunId);
                }

                _nextSequence++;
                throw new WorkflowTokenTimeoutException(stepName, token.TokenId);
            }

            WorkflowWaitSuspendResult suspended = await _store.SuspendForWaitAsync(
                RunId,
                _leaseToken,
                sequence,
                stepName,
                token.TokenId,
                timeout: null,
                stepAlreadyRecorded: true,
                cancellationToken);

            if (!suspended.LeaseValid)
            {
                throw new WorkflowLeaseLostException(RunId);
            }

            TimeSpan? remainingDelay = token.ExpiresAt is { } e
                ? (e > StoreNow ? e - StoreNow : TimeSpan.Zero)
                : null;
            string? dedupKey = token.ExpiresAt is not null ? $"wf-timeout:{RunId:N}:{sequence}" : null;
            throw new WorkflowSuspendedException(token.ExpiresAt, dedupKey, remainingDelay);
        }

        throw new InvalidOperationException(
            $"Workflow wait token '{token.TokenId}' has unexpected status '{token.Status}'.");
    }

    private void ValidateReplay(
        int sequence,
        WorkflowStepRecord existing,
        string expectedStepName,
        string expectedStepKind)
    {
        if (!string.Equals(existing.StepKey, expectedStepName, StringComparison.Ordinal) ||
            !string.Equals(existing.StepKind, expectedStepKind, StringComparison.Ordinal))
        {
            throw new WorkflowReplayException(
                RunId,
                sequence,
                existing.StepKey,
                expectedStepName,
                existing.StepKind,
                expectedStepKind);
        }
    }

    private static void ValidateStepName(string stepName)
    {
        if (!KernJobsValidator.IsValidName(stepName))
        {
            throw new ArgumentException(
                $"Step name '{stepName}' must match '^[a-z][a-z0-9:._-]*$'.",
                nameof(stepName));
        }
    }

    private sealed record SleepMarker(DateTimeOffset WakeAt);

    private sealed record WaitMarker(string TokenId);
}
