using Kern.Core;
using Kern.Core.Pagination;
using Kern.Core.Search;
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
                seededAt.AddHours(-3),
                OwnerId: "demo-user"),
            new TaskItem(
                2,
                "Inspect Inertia v3 partial and deferred props",
                "Reload optional tips and observe deferred statistics arriving after initial render.",
                false,
                seededAt.AddHours(-2),
                OwnerId: "admin-user"),
            new TaskItem(
                3,
                "Verify zero-script Blazor SSR page at /ssr",
                "Check responsive table scrolling and light/dark theme contrast without JavaScript.",
                false,
                seededAt.AddHours(-1),
                OwnerId: "demo-user"),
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

    public Task<Paginated<TaskItem>> GetPageAsync(PageQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<Paginated<TaskItem>>(cancellationToken);
        }

        string sort = TaskPagination.NormalizeSort(query.Sort);
        bool descending = query.Direction == SortDirection.Descending;

        TaskItem[] snapshot;
        lock (_lock)
        {
            snapshot = [.. _tasks];
        }

        IEnumerable<TaskItem> ordered = (sort, descending) switch
        {
            (TaskPagination.SortTitle, true) => snapshot.OrderByDescending(static task => task.Title, StringComparer.Ordinal).ThenByDescending(static task => task.Id),
            (TaskPagination.SortTitle, false) => snapshot.OrderBy(static task => task.Title, StringComparer.Ordinal).ThenBy(static task => task.Id),
            (TaskPagination.SortCreatedAt, true) => snapshot.OrderByDescending(static task => task.CreatedAt).ThenByDescending(static task => task.Id),
            (TaskPagination.SortCreatedAt, false) => snapshot.OrderBy(static task => task.CreatedAt).ThenBy(static task => task.Id),
            (TaskPagination.SortDone, true) => snapshot.OrderByDescending(static task => task.Done).ThenByDescending(static task => task.Id),
            (TaskPagination.SortDone, false) => snapshot.OrderBy(static task => task.Done).ThenBy(static task => task.Id),
            (_, true) => snapshot.OrderByDescending(static task => task.Id),
            _ => snapshot.OrderBy(static task => task.Id),
        };

        return Task.FromResult(ordered.Paginate(query));
    }

    public Task<Paginated<SearchHit<TaskItem>>> SearchAsync(
        SearchQuery searchQuery,
        PageQuery pageQuery,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(searchQuery);
        ArgumentNullException.ThrowIfNull(pageQuery);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<Paginated<SearchHit<TaskItem>>>(cancellationToken);
        }

        TaskItem[] snapshot;
        lock (_lock)
        {
            snapshot = [.. _tasks];
        }

        Paginated<SearchHit<TaskItem>> page = snapshot.SearchInMemory(
            static task => string.IsNullOrEmpty(task.Notes) ? task.Title : $"{task.Title} — {task.Notes}",
            static task => task.Id,
            searchQuery,
            pageQuery);

        return Task.FromResult(page);
    }

    public Task<CursorPage<TaskItem>> GetCursorPageAsync(
        CursorQuery query,
        IKernCursorCodec cursorCodec,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(cursorCodec);
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<CursorPage<TaskItem>>(cancellationToken);
        }

        string sort = TaskPagination.NormalizeSort(query.Sort);
        TaskItem[] snapshot;
        lock (_lock)
        {
            snapshot = [.. _tasks];
        }

        CursorPage<TaskItem> page = sort switch
        {
            TaskPagination.SortTitle => snapshot.CursorPaginate(
                query,
                sort,
                static task => task.Title,
                static task => task.Id,
                cursorCodec,
                TaskPagination.CursorPurpose),
            TaskPagination.SortCreatedAt => snapshot.CursorPaginate(
                query,
                sort,
                static task => task.CreatedAt,
                static task => task.Id,
                cursorCodec,
                TaskPagination.CursorPurpose),
            TaskPagination.SortDone => snapshot.CursorPaginate(
                query,
                sort,
                static task => task.Done,
                static task => task.Id,
                cursorCodec,
                TaskPagination.CursorPurpose),
            _ => snapshot.CursorPaginate(
                query,
                TaskPagination.SortId,
                static task => task.Id,
                static task => task.Id,
                cursorCodec,
                TaskPagination.CursorPurpose),
        };

        return Task.FromResult(page);
    }

    public Task<TaskItem?> GetByIdAsync(int id, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<TaskItem?>(cancellationToken);
        }

        lock (_lock)
        {
            return Task.FromResult(_tasks.FirstOrDefault(task => task.Id == id));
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

    public Task<TaskItem> AddAsync(string title, string? notes, CancellationToken cancellationToken, string? ownerId = null)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<TaskItem>(cancellationToken);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(title);

        string normalizedTitle = title.Trim();
        string normalizedNotes = string.IsNullOrWhiteSpace(notes) ? string.Empty : notes.Trim();
        string? normalizedOwnerId = string.IsNullOrWhiteSpace(ownerId) ? null : ownerId.Trim();

        lock (_lock)
        {
            TaskItem item = new(
                _nextId++,
                normalizedTitle,
                normalizedNotes,
                Done: false,
                _timeProvider.GetUtcNow(),
                normalizedOwnerId);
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

    public Task<bool> DeleteAsync(int id, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<bool>(cancellationToken);
        }

        return Task.FromResult(Remove(id));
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
