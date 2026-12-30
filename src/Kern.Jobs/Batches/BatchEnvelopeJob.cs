using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Kern.Core.Diagnostics;
using Kern.Core.Locks;
using Kern.Jobs.Worker;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Jobs.Batches;

internal sealed record BatchEnvelopeJob(Guid BatchId, int Sequence) : IKernJob
{
    public const string JobName = KernJobsValidator.ReservedBatchItemJobName;
}

internal sealed class BatchEnvelopeJobHandler : IKernJobHandler<BatchEnvelopeJob>
{
    private readonly IJobBatchStore _batchStore;
    private readonly IQueueDriver _queueDriver;
    private readonly KernJobRegistry _registry;
    private readonly IServiceProvider _services;
    private readonly TimeProvider _timeProvider;
    private readonly KernJobExecutionContext _executionContext;
    private readonly IKernLock? _distributedLock;

    public BatchEnvelopeJobHandler(
        IJobBatchStore batchStore,
        IQueueDriver queueDriver,
        KernJobRegistry registry,
        IServiceProvider services,
        TimeProvider timeProvider,
        KernJobExecutionContext executionContext,
        IKernLock? distributedLock = null)
    {
        ArgumentNullException.ThrowIfNull(batchStore);
        ArgumentNullException.ThrowIfNull(queueDriver);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(executionContext);

        _batchStore = batchStore;
        _queueDriver = queueDriver;
        _registry = registry;
        _services = services;
        _timeProvider = timeProvider;
        _executionContext = executionContext;
        _distributedLock = distributedLock;
    }

    public async Task HandleAsync(BatchEnvelopeJob job, CancellationToken cancellationToken)
    {
        await _batchStore.EnsureSchemaAsync(cancellationToken);

        JobBatchRecord? batch = await _batchStore.GetBatchAsync(job.BatchId, cancellationToken);
        if (batch is null || batch.Status == JobBatchStatus.Cancelled)
        {
            return;
        }

        JobBatchItemRecord? item = await _batchStore.GetItemAsync(job.BatchId, job.Sequence, cancellationToken);
        if (item is null || item.Status is not (JobBatchItemStatus.Pending or JobBatchItemStatus.Dispatched))
        {
            return;
        }

        if (!_registry.TryGet(item.JobType, out KernJobRegistration? registration) || registration is null)
        {
            BatchTransitionResult failUnreg = await _batchStore.FailItemAsync(
                job.BatchId,
                job.Sequence,
                "UnregisteredJobException",
                $"Job type '{item.JobType}' is not registered.",
                cancellationToken);
            await DispatchTransitionAsync(batch, failUnreg, cancellationToken);
            return;
        }

        using CancellationTokenSource? timeoutCts = registration.Options.Timeout is { } timeout
            ? new CancellationTokenSource(timeout, _timeProvider)
            : null;
        using CancellationTokenSource innerCts = timeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        IKernLockLease? overlapLease = null;
        try
        {
            KernJobRegistry.IJobInvoker invoker = _registry.GetInvoker(registration);
            object innerJob = invoker.Deserialize(item.PayloadJson);

            KernJobOverlapLock.OverlapLockResult lockResult = await KernJobOverlapLock.TryAcquireAsync(
                _distributedLock,
                registration,
                innerJob,
                Activity.Current,
                innerCts.Token);

            if (!lockResult.IsAcquired)
            {
                _executionContext.OverlapDeferredDelay = registration.Options.OverlapReleaseDelay;
                return;
            }

            overlapLease = lockResult.Lease;
            if (overlapLease is not null)
            {
                _executionContext.SetActiveOverlapLease(overlapLease, registration.Options.OverlapLockTtl);
            }

            await invoker.InvokeAsync(_services, innerJob, innerCts.Token);
        }
        catch (JsonException)
        {
            // Never propagate JsonException messages because they can include raw payload fragments (Rule 14).
            BatchTransitionResult jsonFail = await _batchStore.FailItemAsync(
                job.BatchId,
                job.Sequence,
                nameof(JsonException),
                "Job payload could not be deserialized.",
                cancellationToken);
            await DispatchTransitionAsync(batch, jsonFail, cancellationToken);
            return;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeoutCts is not null && timeoutCts.IsCancellationRequested)
        {
            if (!_executionContext.IsFinalAttempt)
            {
                throw;
            }

            string message = $"Job exceeded configured timeout of {registration.Options.Timeout?.ToString("c", CultureInfo.InvariantCulture)}.";
            BatchTransitionResult timeoutFail = await _batchStore.FailItemAsync(
                job.BatchId,
                job.Sequence,
                nameof(TimeoutException),
                message,
                cancellationToken);
            await DispatchTransitionAsync(batch, timeoutFail, cancellationToken);
            return;
        }
#pragma warning disable CA1031 // Batch handler isolates inner job failures to coordinate retries and catch/finally callbacks.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (!_executionContext.IsFinalAttempt)
            {
                throw;
            }

            BatchTransitionResult failed = await _batchStore.FailItemAsync(
                job.BatchId,
                job.Sequence,
                ex.GetType().Name,
                KernJobRedactor.RedactMessage(ex.Message),
                cancellationToken);
            await DispatchTransitionAsync(batch, failed, cancellationToken);
            return;
        }
        finally
        {
            if (overlapLease is not null)
            {
                _executionContext.ClearActiveOverlapLease();
                await overlapLease.DisposeAsync();
            }
        }

        BatchTransitionResult completed = await _batchStore.CompleteItemAsync(
            job.BatchId,
            job.Sequence,
            cancellationToken);
        await DispatchTransitionAsync(batch, completed, cancellationToken);
    }

    private async Task DispatchTransitionAsync(
        JobBatchRecord batch,
        BatchTransitionResult transition,
        CancellationToken cancellationToken)
    {
        if (!transition.Applied)
        {
            return;
        }

        if (transition.NextChainItem is { } nextItem)
        {
            await DispatchBatchItemAsync(_queueDriver, _batchStore, batch.Id, nextItem.Sequence, nextItem.Queue, nextItem.MaxAttempts, cancellationToken);
        }

        if (transition.CatchCallback is { } catchCb)
        {
            await DispatchCallbackAsync(batch, "catch", catchCb, cancellationToken);
        }

        if (transition.ThenCallback is { } thenCb)
        {
            await DispatchCallbackAsync(batch, "then", thenCb, cancellationToken);
        }

        if (transition.FinallyCallback is { } finallyCb)
        {
            await DispatchCallbackAsync(batch, "finally", finallyCb, cancellationToken);
        }

        if (transition.BatchFinished)
        {
            RecordTransition(batch.Mode, transition.Status.ToDbString());
        }
    }

    private async Task DispatchCallbackAsync(
        JobBatchRecord batch,
        string kind,
        JobBatchCallbackSpec callback,
        CancellationToken cancellationToken)
    {
        string dedupKey = $"kern:batch:{batch.Id:N}:cb:{kind}";
        _ = await _queueDriver.PushAsync(
            new QueueEnqueueItem(
                callback.Queue,
                callback.JobType,
                callback.PayloadJson,
                callback.MaxAttempts,
                TimeSpan.Zero,
                dedupKey),
            cancellationToken);

        _ = await _batchStore.MarkCallbackDispatchedAsync(batch.Id, kind, cancellationToken);
        RecordTransition(batch.Mode, $"callback_{kind}");
    }

    internal static async Task DispatchBatchItemAsync(
        IQueueDriver queueDriver,
        IJobBatchStore batchStore,
        Guid batchId,
        int sequence,
        string queue,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        string payloadJson = JsonSerializer.Serialize(new BatchEnvelopeJob(batchId, sequence), KernJobRegistry.SerializerOptions);
        string dedupKey = $"kern:batch:{batchId:N}:item:{sequence}";

        QueueEnqueueResult enqueued = await queueDriver.PushAsync(
            new QueueEnqueueItem(
                queue,
                BatchEnvelopeJob.JobName,
                payloadJson,
                maxAttempts,
                TimeSpan.Zero,
                dedupKey),
            cancellationToken);

        if (enqueued.JobId is { } queueJobId)
        {
            _ = await batchStore.MarkItemDispatchedAsync(batchId, sequence, queueJobId, cancellationToken);
        }
    }

    internal static void RecordTransition(JobBatchMode mode, string outcome)
    {
        TagList tags = new()
        {
            { "kern.batch.mode", mode.ToDbString() },
            { "kern.batch.outcome", outcome },
        };
        KernDiagnostics.JobBatchTransitions.Add(1, tags);
    }
}
