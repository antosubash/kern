using Kern.Core.Audit;

namespace Kern.Jobs.Audit;

/// <summary>
/// Durable job payload for pruning expired audit trail events across nodes.
/// </summary>
public sealed record AuditPruneJob(int? RetentionDays = null) : IKernJob;

public sealed class AuditPruneJobHandler : IKernJobHandler<AuditPruneJob>
{
    public const string JobName = "kern.audit.prune";

    private readonly IKernAuditLog _auditLog;

    public AuditPruneJobHandler(IKernAuditLog auditLog)
    {
        ArgumentNullException.ThrowIfNull(auditLog);
        _auditLog = auditLog;
    }

    public async Task HandleAsync(AuditPruneJob job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);

        TimeSpan? olderThan = job.RetentionDays is > 0
            ? TimeSpan.FromDays(Math.Min(job.RetentionDays.Value, 3650))
            : null;

        _ = await _auditLog.PruneAsync(olderThan, cancellationToken);
    }
}

public static class AuditPruneJobExtensions
{
    public static KernJobsOptions RegisterAuditPrune(
        this KernJobsOptions jobs,
        Action<KernJobOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        return jobs.RegisterJob<AuditPruneJob, AuditPruneJobHandler>(
            name: AuditPruneJobHandler.JobName,
            configure: configure);
    }

    public static KernJobsOptions ScheduleAuditPrune(
        this KernJobsOptions jobs,
        string name = AuditPruneJobHandler.JobName,
        string cronExpression = "30 2 * * *",
        int? retentionDays = null,
        string timeZone = "UTC",
        Action<KernJobOptions>? configureJob = null)
    {
        ArgumentNullException.ThrowIfNull(jobs);

        if (retentionDays is <= 0 or > 3650)
        {
            throw new ArgumentOutOfRangeException(
                nameof(retentionDays),
                "RetentionDays must be between 1 and 3650 when specified.");
        }

        _ = jobs.RegisterAuditPrune(configureJob);
        return jobs.Schedule<AuditPruneJob>(
            name: name,
            cronExpression: cronExpression,
            factory: _ => new AuditPruneJob(retentionDays),
            timeZone: timeZone);
    }
}
