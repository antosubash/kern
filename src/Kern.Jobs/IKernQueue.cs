namespace Kern.Jobs;

#pragma warning disable CA1711 // Domain name for durable job queue dispatcher, not a collection type.
public interface IKernQueue
#pragma warning restore CA1711
{
    Task<QueueEnqueueResult> DispatchAsync<TJob>(
        TJob job,
        KernDispatchOptions? options = null,
        CancellationToken cancellationToken = default)
        where TJob : IKernJob;

    Task<int> DispatchBulkAsync<TJob>(
        IEnumerable<TJob> jobs,
        KernDispatchOptions? options = null,
        CancellationToken cancellationToken = default)
        where TJob : IKernJob;
}
