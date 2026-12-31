using Kern.Core.Locks;
using Kern.Jobs;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Microsoft.Extensions.Logging;

namespace Kern.Playground.Jobs;

public sealed partial class SummarizeTasksHandler : IKernJobHandler<SummarizeTasksJob>
{
    public const string LockName = "playground:summarize-tasks";
    private static readonly string _lockNameHash = KernLockValidation.ComputeTelemetryHash(LockName);
    private static readonly TimeSpan _lockTtl = TimeSpan.FromMinutes(1);

    private readonly ITaskRepository _repository;
    private readonly IKernLock _locks;
    private readonly ILogger<SummarizeTasksHandler> _logger;

    public SummarizeTasksHandler(
        ITaskRepository repository,
        IKernLock locks,
        ILogger<SummarizeTasksHandler> logger)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(locks);
        ArgumentNullException.ThrowIfNull(logger);

        _repository = repository;
        _locks = locks;
        _logger = logger;
    }

    public async Task HandleAsync(SummarizeTasksJob job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);

        await using IKernLockLease? lease = await _locks.TryAcquireAsync(
            LockName,
            _lockTtl,
            cancellationToken: cancellationToken);

        if (lease is null)
        {
            LogTaskSummarySkipped(_logger, job.Reason, _lockNameHash);
            return;
        }

        IReadOnlyList<TaskItem> tasks = await _repository.GetAllAsync(cancellationToken);
        int completedCount = tasks.Count(static task => task.Done);
        LogTaskSummary(_logger, job.Reason, tasks.Count, completedCount, lease.FencingToken);
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Task summary ({Reason}): {TotalCount} total, {CompletedCount} completed (fencing token {FencingToken}).")]
    private static partial void LogTaskSummary(
        ILogger logger,
        string reason,
        int totalCount,
        int completedCount,
        long fencingToken);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Task summary ({Reason}) skipped because distributed lock {LockNameHash} is already held.")]
    private static partial void LogTaskSummarySkipped(
        ILogger logger,
        string reason,
        string lockNameHash);
}
