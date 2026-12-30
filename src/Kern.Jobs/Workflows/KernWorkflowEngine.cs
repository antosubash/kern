using System.Text.Json;

namespace Kern.Jobs.Workflows;

public sealed class KernWorkflowEngine : IKernWorkflowEngine
{
    private const int _minLimit = 1;
    private const int _maxLimit = 500;

    private readonly IWorkflowStore _store;
    private readonly KernWorkflowRegistry _registry;
    private readonly IKernQueue _queue;
    private readonly KernJobsOptions _options;

    public KernWorkflowEngine(
        IWorkflowStore store,
        KernWorkflowRegistry registry,
        IKernQueue queue,
        KernJobsOptions options)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(options);

        _store = store;
        _registry = registry;
        _queue = queue;
        _options = options;
    }

    public async Task<WorkflowStartResult> StartAsync<TWorkflow>(
        TWorkflow workflow,
        WorkflowStartOptions? options = null,
        CancellationToken cancellationToken = default)
        where TWorkflow : IKernWorkflow
    {
        ArgumentNullException.ThrowIfNull(workflow);

        KernWorkflowRegistration registration = _registry.GetRequired(typeof(TWorkflow));
        string targetQueue = options?.Queue ?? registration.Options.Queue ?? _options.DefaultQueue;

        if (!KernJobsValidator.IsValidQueueName(targetQueue))
        {
            throw new ArgumentException(
                $"Queue name '{targetQueue}' must match '^[a-z][a-z0-9:._-]*$'.",
                nameof(options));
        }

        string? deduplicationKey = options?.DeduplicationKey;
        if (deduplicationKey is not null && string.IsNullOrWhiteSpace(deduplicationKey))
        {
            throw new ArgumentException(
                "DeduplicationKey must not be empty or whitespace when specified.",
                nameof(options));
        }

        string inputJson = JsonSerializer.Serialize(workflow, KernWorkflowRegistry.SerializerOptions);
        WorkflowCreateRequest request = new(
            Guid.CreateVersion7(),
            registration.Name,
            targetQueue,
            inputJson,
            registration.Options.MaxAttempts,
            deduplicationKey);

        await _store.EnsureSchemaAsync(cancellationToken);
        WorkflowStartResult result = await _store.CreateRunAsync(request, cancellationToken);

        if (result.Created)
        {
            await _queue.DispatchAsync(
                new WorkflowAdvanceJob(result.RunId),
                new KernDispatchOptions
                {
                    Queue = targetQueue,
                    DeduplicationKey = $"wf-start:{result.RunId:N}",
                },
                cancellationToken);
        }

        return result;
    }

    public async Task<WorkflowTokenResolveResult> ResolveTokenAsync<TPayload>(
        string tokenId,
        TPayload payload,
        CancellationToken cancellationToken = default)
    {
        if (!KernJobsValidator.IsValidTokenId(tokenId))
        {
            throw new ArgumentException(
                "TokenId must match '^[a-zA-Z0-9._-]{16,128}$'.",
                nameof(tokenId));
        }

        string payloadJson = JsonSerializer.Serialize(payload, KernWorkflowRegistry.SerializerOptions);

        await _store.EnsureSchemaAsync(cancellationToken);
        WorkflowTokenResolveResult result = await _store.ResolveTokenAsync(tokenId, payloadJson, cancellationToken);

        if (result.Resolved && result.RunId is { } runId)
        {
            WorkflowRunDetails? details = await _store.GetDetailsAsync(runId, cancellationToken);
            string targetQueue = details?.Run.Queue ?? _options.DefaultQueue;

            await _queue.DispatchAsync(
                new WorkflowAdvanceJob(runId),
                new KernDispatchOptions
                {
                    Queue = targetQueue,
                    DeduplicationKey = $"wf-token:{tokenId}",
                },
                cancellationToken);
        }

        return result;
    }

    public async Task<bool> CancelAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        if (runId == Guid.Empty)
        {
            return false;
        }

        await _store.EnsureSchemaAsync(cancellationToken);
        return await _store.CancelRunAsync(runId, cancellationToken);
    }

    public async Task<WorkflowRunDetails?> GetDetailsAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        if (runId == Guid.Empty)
        {
            return null;
        }

        await _store.EnsureSchemaAsync(cancellationToken);
        return await _store.GetDetailsAsync(runId, cancellationToken);
    }

    public async Task<IReadOnlyList<WorkflowRunSummary>> ListRunsAsync(
        WorkflowStatus? status = null,
        int limit = 20,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, _minLimit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, _maxLimit);

        await _store.EnsureSchemaAsync(cancellationToken);
        return await _store.ListRunsAsync(status, limit, cancellationToken);
    }
}
