namespace Kern.Playground.Services;

public sealed record TaskAuditEntry(int TaskId, string Title, DateTimeOffset RecordedAt);

public interface ITaskAuditLog
{
    Task RecordAsync(int taskId, string title, CancellationToken cancellationToken);

    IReadOnlyList<TaskAuditEntry> GetEntries();
}
