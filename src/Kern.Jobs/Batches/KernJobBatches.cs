using System.Text.Json;

namespace Kern.Jobs.Batches;

public sealed class KernJobBatches : IKernJobBatches
{
    private readonly IJobBatchStore _batchStore;
    private readonly IQueueDriver _queueDriver;
    private readonly KernJobRegistry _registry;
    private readonly KernJobsOptions _options;

    public KernJobBatches(
        IJobBatchStore batchStore,
        IQueueDriver queueDriver,
        KernJobRegistry registry,
        KernJobsOptions options)
    {
        ArgumentNullException.ThrowIfNull(batchStore);
        ArgumentNullException.ThrowIfNull(queueDriver);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(options);

        _batchStore = batchStore;
        _queueDriver = queueDriver;
        _registry = registry;
        _options = options;
    }

    public JobBatchBuilder Batch(string name)
    {
        KernJobsValidator.ValidateBatchName(name);
        return new JobBatchBuilder(name, JobBatchMode.Batch, _batchStore, _queueDriver, _registry, _options);
    }

    public JobBatchBuilder Chain(string name)
    {
        KernJobsValidator.ValidateBatchName(name);
        return new JobBatchBuilder(name, JobBatchMode.Chain, _batchStore, _queueDriver, _registry, _options);
    }

    public async Task<JobBatchProgress?> GetProgressAsync(Guid batchId, CancellationToken cancellationToken = default)
    {
        await _batchStore.EnsureSchemaAsync(cancellationToken);
        JobBatchRecord? record = await _batchStore.GetBatchAsync(batchId, cancellationToken);
        return record?.ToProgress();
    }

    public async Task<IReadOnlyList<JobBatchSummary>> ListAsync(
        int limit = 25,
        JobBatchStatus? status = null,
        CancellationToken cancellationToken = default)
    {
        await _batchStore.EnsureSchemaAsync(cancellationToken);
        return await _batchStore.ListBatchesAsync(limit, status, cancellationToken);
    }

    public async Task<bool> CancelAsync(Guid batchId, CancellationToken cancellationToken = default)
    {
        await _batchStore.EnsureSchemaAsync(cancellationToken);
        bool cancelled = await _batchStore.CancelBatchAsync(batchId, cancellationToken);
        if (cancelled)
        {
            JobBatchRecord? batch = await _batchStore.GetBatchAsync(batchId, cancellationToken);
            if (batch is not null)
            {
                BatchEnvelopeJobHandler.RecordTransition(batch.Mode, "cancelled");
            }
        }

        return cancelled;
    }
}

public sealed class JobBatchBuilder
{
    private readonly string _name;
    private readonly JobBatchMode _mode;
    private readonly IJobBatchStore _batchStore;
    private readonly IQueueDriver _queueDriver;
    private readonly KernJobRegistry _registry;
    private readonly KernJobsOptions _options;
    private readonly List<JobBatchItemSpec> _items = [];
    private bool _allowFailures;
    private JobBatchCallbackSpec? _thenCallback;
    private JobBatchCallbackSpec? _catchCallback;
    private JobBatchCallbackSpec? _finallyCallback;

    internal JobBatchBuilder(
        string name,
        JobBatchMode mode,
        IJobBatchStore batchStore,
        IQueueDriver queueDriver,
        KernJobRegistry registry,
        KernJobsOptions options)
    {
        _name = name;
        _mode = mode;
        _batchStore = batchStore;
        _queueDriver = queueDriver;
        _registry = registry;
        _options = options;
    }

    public JobBatchBuilder Add<TJob>(TJob job, string? queue = null)
        where TJob : IKernJob
    {
        ArgumentNullException.ThrowIfNull(job);
        if (_items.Count >= KernJobsValidator.MaxBatchItems)
        {
            throw new InvalidOperationException(
                $"Batch cannot contain more than {KernJobsValidator.MaxBatchItems} jobs.");
        }

        (string targetQueue, string jobType, string payloadJson, int maxAttempts) = SerializeJob(job, queue);
        _items.Add(new JobBatchItemSpec(targetQueue, jobType, payloadJson, maxAttempts));
        return this;
    }

    public JobBatchBuilder AllowFailures(bool allow = true)
    {
        _allowFailures = allow;
        return this;
    }

    public JobBatchBuilder Then<TJob>(TJob job, string? queue = null)
        where TJob : IKernJob
    {
        ArgumentNullException.ThrowIfNull(job);
        (string targetQueue, string jobType, string payloadJson, int maxAttempts) = SerializeJob(job, queue);
        _thenCallback = new JobBatchCallbackSpec(targetQueue, jobType, payloadJson, maxAttempts);
        return this;
    }

    public JobBatchBuilder Catch<TJob>(TJob job, string? queue = null)
        where TJob : IKernJob
    {
        ArgumentNullException.ThrowIfNull(job);
        (string targetQueue, string jobType, string payloadJson, int maxAttempts) = SerializeJob(job, queue);
        _catchCallback = new JobBatchCallbackSpec(targetQueue, jobType, payloadJson, maxAttempts);
        return this;
    }

    public JobBatchBuilder Finally<TJob>(TJob job, string? queue = null)
        where TJob : IKernJob
    {
        ArgumentNullException.ThrowIfNull(job);
        (string targetQueue, string jobType, string payloadJson, int maxAttempts) = SerializeJob(job, queue);
        _finallyCallback = new JobBatchCallbackSpec(targetQueue, jobType, payloadJson, maxAttempts);
        return this;
    }

    public async Task<JobBatchProgress> DispatchAsync(CancellationToken cancellationToken = default)
    {
        if (_items.Count == 0)
        {
            throw new InvalidOperationException("Cannot dispatch an empty batch or chain.");
        }

        await _batchStore.EnsureSchemaAsync(cancellationToken);
        await _queueDriver.EnsureSchemaAsync(cancellationToken);

        Guid batchId = Guid.NewGuid();
        CreateBatchRequest request = new(
            batchId,
            _name,
            _mode,
            _allowFailures,
            _items,
            _thenCallback,
            _catchCallback,
            _finallyCallback);

        JobBatchRecord created = await _batchStore.CreateBatchAsync(request, cancellationToken);

        if (_mode == JobBatchMode.Chain)
        {
            JobBatchItemSpec first = _items[0];
            await BatchEnvelopeJobHandler.DispatchBatchItemAsync(
                _queueDriver,
                _batchStore,
                batchId,
                0,
                first.Queue,
                first.MaxAttempts,
                cancellationToken);
        }
        else
        {
            for (int i = 0; i < _items.Count; i++)
            {
                JobBatchItemSpec item = _items[i];
                await BatchEnvelopeJobHandler.DispatchBatchItemAsync(
                    _queueDriver,
                    _batchStore,
                    batchId,
                    i,
                    item.Queue,
                    item.MaxAttempts,
                    cancellationToken);
            }
        }

        BatchEnvelopeJobHandler.RecordTransition(_mode, "created");
        JobBatchRecord? refreshed = await _batchStore.GetBatchAsync(batchId, cancellationToken);
        return (refreshed ?? created).ToProgress();
    }

    private (string Queue, string JobType, string PayloadJson, int MaxAttempts) SerializeJob<TJob>(TJob job, string? queue)
        where TJob : IKernJob
    {
        KernJobRegistration registration = _registry.GetRequired(typeof(TJob));
        string targetQueue = queue ?? registration.Options.Queue ?? _options.DefaultQueue;
        if (!KernJobsValidator.IsValidQueueName(targetQueue))
        {
            throw new ArgumentException(
                $"Queue name '{targetQueue}' must match '^[a-z][a-z0-9:._-]*$'.",
                nameof(queue));
        }

        string payloadJson = JsonSerializer.Serialize(job, KernJobRegistry.SerializerOptions);
        return (targetQueue, registration.Name, payloadJson, registration.Options.MaxAttempts);
    }
}
