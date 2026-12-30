using Kern.Core;
using Kern.Playground.Models;

namespace Kern.Playground.Services;

public sealed class InMemoryTaskRepository : ITaskRepository
{
    private readonly Lock _lock = new();
    private readonly TimeProvider _timeProvider;
    private readonly List<TaskItem> _tasks;
    private int _nextId;

    public InMemoryTaskRepository(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;

        DateTimeOffset seededAt = _timeProvider.GetUtcNow();
        _tasks =
        [
            new TaskItem(
                1,
                "Review single-file wiring in Bootstrap/AppOptions.cs",
                "Confirm startup validation, health endpoint, and middleware order.",
                true,
                seededAt.AddHours(-3)),
            new TaskItem(
                2,
                "Inspect Inertia v3 partial and deferred props",
                "Reload optional tips and observe deferred statistics arriving after initial render.",
                false,
                seededAt.AddHours(-2)),
            new TaskItem(
                3,
                "Verify zero-script Blazor SSR page at /ssr",
                "Check responsive table scrolling and light/dark theme contrast without JavaScript.",
                false,
                seededAt.AddHours(-1)),
        ];
        _nextId = _tasks.Count + 1;
    }

    public Task<IReadOnlyList<TaskItem>> GetAllAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlyList<TaskItem>>(cancellationToken);
        }

        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<TaskItem>>([.. _tasks]);
        }
    }

    public Task<int> CountAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<int>(cancellationToken);
        }

        lock (_lock)
        {
            return Task.FromResult(_tasks.Count);
        }
    }

    public Task<TaskItem> AddAsync(string title, string? notes, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<TaskItem>(cancellationToken);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(title);

        string normalizedTitle = title.Trim();
        string normalizedNotes = string.IsNullOrWhiteSpace(notes) ? string.Empty : notes.Trim();

        lock (_lock)
        {
            TaskItem item = new(
                _nextId++,
                normalizedTitle,
                normalizedNotes,
                Done: false,
                _timeProvider.GetUtcNow());
            _tasks.Add(item);
            return Task.FromResult(item);
        }
    }

    public Task<TaskItem?> PatchAsync(
        int id,
        Sometimes<string> title,
        Sometimes<string?> notes,
        Sometimes<bool> done,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<TaskItem?>(cancellationToken);
        }

        string? normalizedTitle = null;
        if (title.IsPresent)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(title.Value);
            normalizedTitle = title.Value.Trim();
        }

        string? normalizedNotes = null;
        if (notes.IsPresent)
        {
            normalizedNotes = string.IsNullOrWhiteSpace(notes.Value) ? string.Empty : notes.Value.Trim();
        }

        lock (_lock)
        {
            int index = _tasks.FindIndex(task => task.Id == id);
            if (index < 0)
            {
                return Task.FromResult<TaskItem?>(null);
            }

            TaskItem current = _tasks[index];
            TaskItem updated = current with
            {
                Title = title.IsPresent ? normalizedTitle! : current.Title,
                Notes = notes.IsPresent ? normalizedNotes! : current.Notes,
                Done = done.IsPresent ? done.Value : current.Done,
            };
            _tasks[index] = updated;
            return Task.FromResult<TaskItem?>(updated);
        }
    }

    public Task<bool> ToggleAsync(int id, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<bool>(cancellationToken);
        }

        lock (_lock)
        {
            int index = _tasks.FindIndex(task => task.Id == id);
            if (index < 0)
            {
                return Task.FromResult(false);
            }

            TaskItem current = _tasks[index];
            _tasks[index] = current with { Done = !current.Done };
            return Task.FromResult(true);
        }
    }

    internal bool Remove(int id)
    {
        lock (_lock)
        {
            int index = _tasks.FindIndex(task => task.Id == id);
            if (index < 0)
            {
                return false;
            }

            _tasks.RemoveAt(index);
            return true;
        }
    }
}
