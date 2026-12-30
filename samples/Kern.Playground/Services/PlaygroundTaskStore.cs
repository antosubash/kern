using System.Diagnostics.CodeAnalysis;
using Kern.Playground.Models;

namespace Kern.Playground.Services;

public sealed class PlaygroundTaskStore
{
    private readonly Lock _lock = new();
    private readonly TimeProvider _timeProvider;
    private readonly List<TaskItem> _tasks;
    private int _nextId;

    public PlaygroundTaskStore(TimeProvider timeProvider)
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

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _tasks.Count;
            }
        }
    }

    [SuppressMessage("Design", "CA1024:Use properties where appropriate", Justification = "Returns a fresh snapshot copy under lock on every call.")]
    public IReadOnlyList<TaskItem> GetAll()
    {
        lock (_lock)
        {
            return [.. _tasks];
        }
    }

    public TaskItem Add(string title, string? notes)
    {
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
            return item;
        }
    }

    public TaskItem? Toggle(int id)
    {
        lock (_lock)
        {
            int index = _tasks.FindIndex(task => task.Id == id);
            if (index < 0)
            {
                return null;
            }

            TaskItem current = _tasks[index];
            TaskItem updated = current with { Done = !current.Done };
            _tasks[index] = updated;
            return updated;
        }
    }
}
