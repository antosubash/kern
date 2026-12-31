namespace Kern.Jobs.Batches;

public sealed class InMemoryJobBatchStore : IJobBatchStore
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<Guid, BatchEntry> _batches = [];

    public InMemoryJobBatchStore(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    public Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<JobBatchRecord> CreateBatchAsync(CreateBatchRequest request, CancellationToken cancellationToken)
    {
        ValidateCreateRequest(request);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_batches.ContainsKey(request.Id))
            {
                throw new InvalidOperationException($"Batch '{request.Id}' already exists.");
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            List<ItemEntry> items = new(request.Items.Count);
            for (int i = 0; i < request.Items.Count; i++)
            {
                JobBatchItemSpec spec = request.Items[i];
                items.Add(new ItemEntry(i, spec.Queue, spec.JobType, spec.PayloadJson, spec.MaxAttempts));
            }

            BatchEntry entry = new(
                request.Id,
                request.Name,
                request.Mode,
                request.AllowFailures,
                request.ThenCallback,
                request.CatchCallback,
                request.FinallyCallback,
                items,
                now);

            _batches.Add(entry.Id, entry);
            return Task.FromResult(entry.ToRecord());
        }
    }

    public Task<JobBatchRecord?> GetBatchAsync(Guid batchId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_batches.TryGetValue(batchId, out BatchEntry? entry) ? entry.ToRecord() : null);
        }
    }

    public Task<JobBatchItemRecord?> GetItemAsync(Guid batchId, int sequence, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_batches.TryGetValue(batchId, out BatchEntry? entry) || sequence < 0 || sequence >= entry.Items.Count)
            {
                return Task.FromResult<JobBatchItemRecord?>(null);
            }

            return Task.FromResult<JobBatchItemRecord?>(entry.Items[sequence].ToRecord(batchId));
        }
    }

    public Task<IReadOnlyList<JobBatchItemRecord>> GetItemsAsync(Guid batchId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_batches.TryGetValue(batchId, out BatchEntry? entry))
            {
                return Task.FromResult<IReadOnlyList<JobBatchItemRecord>>([]);
            }

            return Task.FromResult<IReadOnlyList<JobBatchItemRecord>>(
                [.. entry.Items.Select(item => item.ToRecord(batchId))]);
        }
    }

    public Task<IReadOnlyList<JobBatchSummary>> ListBatchesAsync(
        int limit,
        JobBatchStatus? statusFilter,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, KernJobsValidator.MaxBatchItems);
        if (statusFilter.HasValue && !Enum.IsDefined(statusFilter.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(statusFilter), $"Unsupported batch status '{statusFilter.Value}'.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            List<JobBatchSummary> result =
            [
                .. _batches.Values
                    .Where(entry => statusFilter is null || entry.Status == statusFilter.Value)
                    .OrderByDescending(static entry => entry.CreatedAt)
                    .ThenByDescending(static entry => entry.Id)
                    .Take(limit)
                    .Select(static entry => entry.ToSummary())
            ];

            return Task.FromResult<IReadOnlyList<JobBatchSummary>>(result);
        }
    }

    public Task<bool> MarkItemDispatchedAsync(
        Guid batchId,
        int sequence,
        long queueJobId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_batches.TryGetValue(batchId, out BatchEntry? batch)
                || batch.Status == JobBatchStatus.Cancelled
                || sequence < 0
                || sequence >= batch.Items.Count)
            {
                return Task.FromResult(false);
            }

            ItemEntry item = batch.Items[sequence];
            if (item.Status != JobBatchItemStatus.Pending)
            {
                return Task.FromResult(false);
            }

            item.Status = JobBatchItemStatus.Dispatched;
            item.QueueJobId = queueJobId;
            if (batch.Status == JobBatchStatus.Pending)
            {
                batch.Status = JobBatchStatus.Running;
            }

            batch.UpdatedAt = _timeProvider.GetUtcNow();
            return Task.FromResult(true);
        }
    }

    public Task<BatchTransitionResult> CompleteItemAsync(
        Guid batchId,
        int sequence,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_batches.TryGetValue(batchId, out BatchEntry? batch) || sequence < 0 || sequence >= batch.Items.Count)
            {
                return Task.FromResult(NoOp(JobBatchStatus.Cancelled));
            }

            ItemEntry item = batch.Items[sequence];
            if (item.Status is not (JobBatchItemStatus.Pending or JobBatchItemStatus.Dispatched))
            {
                return Task.FromResult(NoOp(batch.Status));
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            item.Status = JobBatchItemStatus.Completed;
            item.CompletedAt = now;
            batch.PendingJobs = Math.Max(0, batch.PendingJobs - 1);
            batch.CompletedJobs++;
            batch.UpdatedAt = now;

            if (batch.Status == JobBatchStatus.Cancelled)
            {
                return Task.FromResult(new BatchTransitionResult(true, batch.Status, null, null, null, null, false));
            }

            JobBatchItemRecord? nextChainItem = null;
            if (batch.Mode == JobBatchMode.Chain && (batch.AllowFailures || batch.Status != JobBatchStatus.Failed))
            {
                ItemEntry? candidate = batch.Items.FirstOrDefault(
                    other => other.Sequence > sequence && other.Status == JobBatchItemStatus.Pending);
                nextChainItem = candidate?.ToRecord(batchId);
            }

            if (batch.PendingJobs == 0)
            {
                bool succeeded = batch.FailedJobs == 0;
                batch.Status = succeeded ? JobBatchStatus.Completed : JobBatchStatus.Failed;
                batch.FinishedAt = now;

                JobBatchCallbackSpec? thenCb = succeeded && !batch.ThenDispatched ? batch.ThenCallback : null;
                JobBatchCallbackSpec? finallyCb = !batch.FinallyDispatched ? batch.FinallyCallback : null;
                return Task.FromResult(new BatchTransitionResult(true, batch.Status, null, thenCb, null, finallyCb, true));
            }

            return Task.FromResult(new BatchTransitionResult(true, batch.Status, nextChainItem, null, null, null, false));
        }
    }

    public Task<BatchTransitionResult> FailItemAsync(
        Guid batchId,
        int sequence,
        string exceptionType,
        string exceptionMessage,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(exceptionType);
        ArgumentNullException.ThrowIfNull(exceptionMessage);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_batches.TryGetValue(batchId, out BatchEntry? batch) || sequence < 0 || sequence >= batch.Items.Count)
            {
                return Task.FromResult(NoOp(JobBatchStatus.Cancelled));
            }

            ItemEntry item = batch.Items[sequence];
            if (item.Status is not (JobBatchItemStatus.Pending or JobBatchItemStatus.Dispatched))
            {
                return Task.FromResult(NoOp(batch.Status));
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            item.Status = JobBatchItemStatus.Failed;
            item.FailureType = exceptionType;
            item.FailureMessage = KernJobRedactor.RedactMessage(exceptionMessage);
            item.CompletedAt = now;
            batch.PendingJobs = Math.Max(0, batch.PendingJobs - 1);
            batch.FailedJobs++;
            batch.UpdatedAt = now;

            if (batch.Status == JobBatchStatus.Cancelled)
            {
                return Task.FromResult(new BatchTransitionResult(true, batch.Status, null, null, null, null, false));
            }

            JobBatchCallbackSpec? catchCb = !batch.CatchDispatched ? batch.CatchCallback : null;
            JobBatchItemRecord? nextChainItem = null;

            if (!batch.AllowFailures)
            {
                batch.Status = JobBatchStatus.Failed;
                int skipped = SkipPendingItems(batch);
                batch.PendingJobs = Math.Max(0, batch.PendingJobs - skipped);
            }
            else if (batch.Mode == JobBatchMode.Chain)
            {
                ItemEntry? candidate = batch.Items.FirstOrDefault(
                    other => other.Sequence > sequence && other.Status == JobBatchItemStatus.Pending);
                nextChainItem = candidate?.ToRecord(batchId);
            }

            if (batch.PendingJobs == 0)
            {
                batch.Status = JobBatchStatus.Failed;
                batch.FinishedAt = now;
                JobBatchCallbackSpec? finallyCb = !batch.FinallyDispatched ? batch.FinallyCallback : null;
                return Task.FromResult(new BatchTransitionResult(true, batch.Status, null, null, catchCb, finallyCb, true));
            }

            return Task.FromResult(new BatchTransitionResult(true, batch.Status, nextChainItem, null, catchCb, null, false));
        }
    }

    public Task<bool> CancelBatchAsync(Guid batchId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_batches.TryGetValue(batchId, out BatchEntry? batch)
                || batch.Status is JobBatchStatus.Completed or JobBatchStatus.Failed or JobBatchStatus.Cancelled)
            {
                return Task.FromResult(false);
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            batch.Status = JobBatchStatus.Cancelled;
            batch.CancelledAt = now;
            batch.FinishedAt = now;
            batch.UpdatedAt = now;
            int skipped = SkipPendingItems(batch);
            batch.PendingJobs = Math.Max(0, batch.PendingJobs - skipped);
            return Task.FromResult(true);
        }
    }

    public Task<bool> MarkCallbackDispatchedAsync(
        Guid batchId,
        string callbackKind,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (callbackKind is not ("then" or "catch" or "finally"))
        {
            throw new ArgumentException($"Unknown callback kind '{callbackKind}'.", nameof(callbackKind));
        }

        lock (_gate)
        {
            if (!_batches.TryGetValue(batchId, out BatchEntry? batch))
            {
                return Task.FromResult(false);
            }

            bool changed = callbackKind switch
            {
                "then" when !batch.ThenDispatched => batch.ThenDispatched = true,
                "catch" when !batch.CatchDispatched => batch.CatchDispatched = true,
                "finally" when !batch.FinallyDispatched => batch.FinallyDispatched = true,
                _ => false,
            };

            if (changed)
            {
                batch.UpdatedAt = _timeProvider.GetUtcNow();
            }

            return Task.FromResult(changed);
        }
    }

    internal static void ValidateCreateRequest(CreateBatchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Id == Guid.Empty)
        {
            throw new ArgumentException("Batch ID must not be empty.", nameof(request));
        }

        KernJobsValidator.ValidateBatchName(request.Name);
        if (!Enum.IsDefined(request.Mode))
        {
            throw new ArgumentOutOfRangeException(nameof(request), $"Unsupported batch mode '{request.Mode}'.");
        }

        ArgumentNullException.ThrowIfNull(request.Items);
        if (request.Items.Count == 0)
        {
            throw new ArgumentException("Batch must contain at least one job.", nameof(request));
        }

        if (request.Items.Count > KernJobsValidator.MaxBatchItems)
        {
            throw new ArgumentException(
                $"Batch must not contain more than {KernJobsValidator.MaxBatchItems} jobs.",
                nameof(request));
        }

        for (int i = 0; i < request.Items.Count; i++)
        {
            JobBatchItemSpec item = request.Items[i];
            ArgumentNullException.ThrowIfNull(item);
            if (!KernJobsValidator.IsValidQueueName(item.Queue))
            {
                throw new ArgumentException($"Batch item {i} queue '{item.Queue}' is invalid.", nameof(request));
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(item.JobType);
            ArgumentException.ThrowIfNullOrWhiteSpace(item.PayloadJson);
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(item.MaxAttempts, 0);
        }
    }

    private static int SkipPendingItems(BatchEntry batch)
    {
        int skipped = 0;
        foreach (ItemEntry item in batch.Items)
        {
            if (item.Status == JobBatchItemStatus.Pending)
            {
                item.Status = JobBatchItemStatus.Skipped;
                skipped++;
            }
        }

        return skipped;
    }

    private static BatchTransitionResult NoOp(JobBatchStatus status) =>
        new(false, status, null, null, null, null, false);

    private sealed class ItemEntry(int sequence, string queue, string jobType, string payloadJson, int maxAttempts)
    {
        public int Sequence { get; } = sequence;
        public string Queue { get; } = queue;
        public string JobType { get; } = jobType;
        public string PayloadJson { get; } = payloadJson;
        public int MaxAttempts { get; } = maxAttempts;
        public JobBatchItemStatus Status { get; set; } = JobBatchItemStatus.Pending;
        public long? QueueJobId { get; set; }
        public string? FailureType { get; set; }
        public string? FailureMessage { get; set; }
        public DateTimeOffset? CompletedAt { get; set; }

        public JobBatchItemRecord ToRecord(Guid batchId) =>
            new(batchId, Sequence, Queue, JobType, PayloadJson, MaxAttempts, Status, QueueJobId, FailureType, FailureMessage, CompletedAt);
    }

    private sealed class BatchEntry(
        Guid id,
        string name,
        JobBatchMode mode,
        bool allowFailures,
        JobBatchCallbackSpec? thenCallback,
        JobBatchCallbackSpec? catchCallback,
        JobBatchCallbackSpec? finallyCallback,
        List<ItemEntry> items,
        DateTimeOffset now)
    {
        public Guid Id { get; } = id;
        public string Name { get; } = name;
        public JobBatchMode Mode { get; } = mode;
        public JobBatchStatus Status { get; set; } = JobBatchStatus.Pending;
        public bool AllowFailures { get; } = allowFailures;
        public int TotalJobs { get; } = items.Count;
        public int PendingJobs { get; set; } = items.Count;
        public int CompletedJobs { get; set; }
        public int FailedJobs { get; set; }
        public JobBatchCallbackSpec? ThenCallback { get; } = thenCallback;
        public JobBatchCallbackSpec? CatchCallback { get; } = catchCallback;
        public JobBatchCallbackSpec? FinallyCallback { get; } = finallyCallback;
        public bool ThenDispatched { get; set; }
        public bool CatchDispatched { get; set; }
        public bool FinallyDispatched { get; set; }
        public DateTimeOffset CreatedAt { get; } = now;
        public DateTimeOffset UpdatedAt { get; set; } = now;
        public DateTimeOffset? FinishedAt { get; set; }
        public DateTimeOffset? CancelledAt { get; set; }
        public List<ItemEntry> Items { get; } = items;

        public JobBatchRecord ToRecord() =>
            new(Id, Name, Mode, Status, AllowFailures, TotalJobs, PendingJobs, CompletedJobs, FailedJobs,
                ThenCallback, CatchCallback, FinallyCallback, ThenDispatched, CatchDispatched, FinallyDispatched,
                CreatedAt, UpdatedAt, FinishedAt, CancelledAt);

        public JobBatchSummary ToSummary() =>
            new(Id, Name, Mode, Status, AllowFailures, TotalJobs, PendingJobs, CompletedJobs, FailedJobs, CreatedAt, FinishedAt);
    }
}
