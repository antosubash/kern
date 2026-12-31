namespace Kern.Jobs.Batches;

public interface IJobBatchStore
{
    Task EnsureSchemaAsync(CancellationToken cancellationToken);

    Task<JobBatchRecord> CreateBatchAsync(CreateBatchRequest request, CancellationToken cancellationToken);

    Task<JobBatchRecord?> GetBatchAsync(Guid batchId, CancellationToken cancellationToken);

    Task<JobBatchItemRecord?> GetItemAsync(Guid batchId, int sequence, CancellationToken cancellationToken);

    Task<IReadOnlyList<JobBatchItemRecord>> GetItemsAsync(Guid batchId, CancellationToken cancellationToken);

    Task<IReadOnlyList<JobBatchSummary>> ListBatchesAsync(
        int limit,
        JobBatchStatus? statusFilter,
        CancellationToken cancellationToken);

    Task<bool> MarkItemDispatchedAsync(
        Guid batchId,
        int sequence,
        long queueJobId,
        CancellationToken cancellationToken);

    Task<BatchTransitionResult> CompleteItemAsync(
        Guid batchId,
        int sequence,
        CancellationToken cancellationToken);

    Task<BatchTransitionResult> FailItemAsync(
        Guid batchId,
        int sequence,
        string exceptionType,
        string exceptionMessage,
        CancellationToken cancellationToken);

    Task<bool> CancelBatchAsync(Guid batchId, CancellationToken cancellationToken);

    Task<bool> MarkCallbackDispatchedAsync(
        Guid batchId,
        string callbackKind,
        CancellationToken cancellationToken);
}
