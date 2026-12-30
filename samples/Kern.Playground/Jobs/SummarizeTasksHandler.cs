using Kern.Jobs;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Microsoft.Extensions.Logging;

namespace Kern.Playground.Jobs;

public sealed partial class SummarizeTasksHandler : IKernJobHandler<SummarizeTasksJob>
{
    private readonly ITaskRepository _repository;
    private readonly ILogger<SummarizeTasksHandler> _logger;

    public SummarizeTasksHandler(ITaskRepository repository, ILogger<SummarizeTasksHandler> logger)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(logger);

        _repository = repository;
        _logger = logger;
    }

    public async Task HandleAsync(SummarizeTasksJob job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);

        IReadOnlyList<TaskItem> tasks = await _repository.GetAllAsync(cancellationToken);
        int completedCount = tasks.Count(static task => task.Done);
        LogTaskSummary(_logger, job.Reason, tasks.Count, completedCount);
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Task summary ({Reason}): {TotalCount} total, {CompletedCount} completed.")]
    private static partial void LogTaskSummary(ILogger logger, string reason, int totalCount, int completedCount);
}
