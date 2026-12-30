using Kern.Jobs;
using Kern.Playground.Services;
using Microsoft.Extensions.Logging;

namespace Kern.Playground.Jobs;

public sealed partial class AuditTaskCreatedHandler : IKernJobHandler<AuditTaskCreatedJob>
{
    private readonly ITaskAuditLog _auditLog;
    private readonly ILogger<AuditTaskCreatedHandler> _logger;

    public AuditTaskCreatedHandler(ITaskAuditLog auditLog, ILogger<AuditTaskCreatedHandler> logger)
    {
        ArgumentNullException.ThrowIfNull(auditLog);
        ArgumentNullException.ThrowIfNull(logger);

        _auditLog = auditLog;
        _logger = logger;
    }

    public async Task HandleAsync(AuditTaskCreatedJob job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);

        await _auditLog.RecordAsync(job.TaskId, job.Title, cancellationToken);
        LogTaskCreated(_logger, job.TaskId);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Recorded audit entry for created task {TaskId}.")]
    private static partial void LogTaskCreated(ILogger logger, int taskId);
}
