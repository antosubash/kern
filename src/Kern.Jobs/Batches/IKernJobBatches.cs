namespace Kern.Jobs.Batches;

public interface IKernJobBatches
{
    JobBatchBuilder Batch(string name);

    JobBatchBuilder Chain(string name);

    Task<JobBatchProgress?> GetProgressAsync(Guid batchId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<JobBatchSummary>> ListAsync(
        int limit = 25,
        JobBatchStatus? status = null,
        CancellationToken cancellationToken = default);

    Task<bool> CancelAsync(Guid batchId, CancellationToken cancellationToken = default);
}
