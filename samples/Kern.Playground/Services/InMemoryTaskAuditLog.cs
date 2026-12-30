namespace Kern.Playground.Services;

/// <summary>
/// Lightweight in-memory demo sink for task audit handlers.
/// Durable audit events persist through the PostgreSQL job queue when <c>DATABASE_URL</c> is set.
/// </summary>
public sealed class InMemoryTaskAuditLog : ITaskAuditLog
{
    private readonly Lock _lock = new();
    private readonly TimeProvider _timeProvider;
    private readonly List<TaskAuditEntry> _entries = [];

    public InMemoryTaskAuditLog(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    public Task RecordAsync(int taskId, string title, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(title);

        TaskAuditEntry entry = new(taskId, title.Trim(), _timeProvider.GetUtcNow());
        lock (_lock)
        {
            _entries.Add(entry);
        }

        return Task.CompletedTask;
    }

    public IReadOnlyList<TaskAuditEntry> GetEntries()
    {
        lock (_lock)
        {
            return [.. _entries];
        }
    }
}
