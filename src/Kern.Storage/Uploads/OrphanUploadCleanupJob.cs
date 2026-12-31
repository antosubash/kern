using Kern.Jobs;

namespace Kern.Storage.Uploads;

/// <summary>
/// Durable job payload for sweeping expired unconfirmed pending uploads across nodes.
/// </summary>
public sealed record OrphanUploadCleanupJob(int BatchSize = OrphanUploadCleanupJob.DefaultBatchSize) : IKernJob
{
    public const int DefaultBatchSize = 100;
}

public sealed class OrphanUploadCleanupJobHandler : IKernJobHandler<OrphanUploadCleanupJob>
{
    public const string JobName = "kern.storage.cleanup-orphans";

    private readonly IKernUploadCoordinator _coordinator;

    public OrphanUploadCleanupJobHandler(IKernUploadCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        _coordinator = coordinator;
    }

    public async Task HandleAsync(OrphanUploadCleanupJob job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);

        int batchSize = job.BatchSize > 0 ? Math.Min(job.BatchSize, 500) : OrphanUploadCleanupJob.DefaultBatchSize;
        _ = await _coordinator.CleanupExpiredAsync(batchSize, cancellationToken);
    }
}

public static class OrphanUploadCleanupJobExtensions
{
    public static KernJobsOptions RegisterOrphanUploadCleanup(
        this KernJobsOptions jobs,
        Action<KernJobOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        return jobs.RegisterJob<OrphanUploadCleanupJob, OrphanUploadCleanupJobHandler>(
            name: OrphanUploadCleanupJobHandler.JobName,
            configure: configure);
    }

    public static KernJobsOptions ScheduleOrphanUploadCleanup(
        this KernJobsOptions jobs,
        string name = OrphanUploadCleanupJobHandler.JobName,
        string cronExpression = "15 * * * *",
        int batchSize = OrphanUploadCleanupJob.DefaultBatchSize,
        string timeZone = "UTC",
        Action<KernJobOptions>? configureJob = null)
    {
        ArgumentNullException.ThrowIfNull(jobs);

        _ = jobs.RegisterOrphanUploadCleanup(configureJob);
        return jobs.Schedule<OrphanUploadCleanupJob>(
            name: name,
            cronExpression: cronExpression,
            factory: _ => new OrphanUploadCleanupJob(batchSize),
            timeZone: timeZone);
    }
}
