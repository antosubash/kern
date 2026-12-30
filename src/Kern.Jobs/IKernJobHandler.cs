namespace Kern.Jobs;

/// <summary>
/// Executes a single attempt of <typeparamref name="TJob"/> inside a fresh dependency scope.
/// </summary>
public interface IKernJobHandler<in TJob>
    where TJob : IKernJob
{
    Task HandleAsync(TJob job, CancellationToken cancellationToken);
}
