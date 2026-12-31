namespace Kern.Jobs;

public interface IQueueDriver
{
    Task EnsureSchemaAsync(CancellationToken cancellationToken);

    Task<QueueEnqueueResult> PushAsync(QueueEnqueueItem item, CancellationToken cancellationToken);

    Task<int> PushBulkAsync(IReadOnlyList<QueueEnqueueItem> items, CancellationToken cancellationToken);

    Task<long?> FindByDeduplicationKeyAsync(
        string queue,
        string deduplicationKey,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ReservedJob>> ReserveBatchAsync(
        string queue,
        int batchSize,
        TimeSpan lease,
        string workerId,
        CancellationToken cancellationToken);

    Task<int> ReapExpiredLeasesAsync(CancellationToken cancellationToken);

    Task<bool> RenewLeaseAsync(long jobId, Guid leaseToken, TimeSpan lease, CancellationToken cancellationToken);

    Task<bool> AckAsync(long jobId, Guid leaseToken, CancellationToken cancellationToken);

    Task<bool> ReleaseAsync(
        long jobId,
        Guid leaseToken,
        TimeSpan delay,
        CancellationToken cancellationToken,
        bool preserveAttempt = false);

    Task<bool> FailAsync(
        long jobId,
        Guid leaseToken,
        string exceptionType,
        string exceptionMessage,
        CancellationToken cancellationToken);

    Task<QueueSizes> GetSizesAsync(string queue, CancellationToken cancellationToken);

    Task<IReadOnlyList<FailedJobRecord>> GetFailedAsync(int limit, CancellationToken cancellationToken);

    Task<int> RetryFailedAsync(long? failedJobId, CancellationToken cancellationToken);

    Task<int> ForgetFailedAsync(long? failedJobId, CancellationToken cancellationToken);

    Task<long> ClearAsync(string queue, CancellationToken cancellationToken);
}
