using Kern.Core;
using Kern.Core.Pagination;
using Kern.Core.Search;
using Kern.Data.Pagination;
using Kern.Data.Search;
using Kern.Playground.Data;
using Kern.Playground.Models;
using Microsoft.EntityFrameworkCore;

namespace Kern.Playground.Services;

public sealed class PostgresTaskRepository : ITaskRepository
{
    private readonly PlaygroundDbContext _dbContext;
    private readonly TimeProvider _timeProvider;

    public PostgresTaskRepository(PlaygroundDbContext dbContext, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _dbContext = dbContext;
        _timeProvider = timeProvider;
    }

    public async Task<IReadOnlyList<TaskItem>> GetAllAsync(CancellationToken cancellationToken)
    {
        List<TaskItem> tasks = await _dbContext.Tasks
            .AsNoTracking()
            .OrderBy(static task => task.Id)
            .Select(static task => new TaskItem(task.Id, task.Title, task.Notes, task.Done, task.CreatedAt, task.OwnerId))
            .ToListAsync(cancellationToken);

        return tasks;
    }

    public async Task<Paginated<TaskItem>> GetPageAsync(PageQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        string sort = TaskPagination.NormalizeSort(query.Sort);
        bool descending = query.Direction == SortDirection.Descending;
        IQueryable<TaskEntity> baseQuery = _dbContext.Tasks.AsNoTracking();

        IOrderedQueryable<TaskEntity> ordered = (sort, descending) switch
        {
            (TaskPagination.SortTitle, true) => baseQuery.OrderByDescending(static task => task.Title).ThenByDescending(static task => task.Id),
            (TaskPagination.SortTitle, false) => baseQuery.OrderBy(static task => task.Title).ThenBy(static task => task.Id),
            (TaskPagination.SortCreatedAt, true) => baseQuery.OrderByDescending(static task => task.CreatedAt).ThenByDescending(static task => task.Id),
            (TaskPagination.SortCreatedAt, false) => baseQuery.OrderBy(static task => task.CreatedAt).ThenBy(static task => task.Id),
            (TaskPagination.SortDone, true) => baseQuery.OrderByDescending(static task => task.Done).ThenByDescending(static task => task.Id),
            (TaskPagination.SortDone, false) => baseQuery.OrderBy(static task => task.Done).ThenBy(static task => task.Id),
            (_, true) => baseQuery.OrderByDescending(static task => task.Id),
            _ => baseQuery.OrderBy(static task => task.Id),
        };

        return await ordered
            .Select(static task => new TaskItem(task.Id, task.Title, task.Notes, task.Done, task.CreatedAt, task.OwnerId))
            .PaginateAsync(query, cancellationToken);
    }

    public Task<Paginated<SearchHit<TaskItem>>> SearchAsync(
        SearchQuery searchQuery,
        PageQuery pageQuery,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(searchQuery);
        ArgumentNullException.ThrowIfNull(pageQuery);

        return _dbContext.Tasks
            .AsNoTracking()
            .PaginateSearchAsync(
                static task => task.SearchVector,
                static task => task.Title + " — " + task.Notes,
                static task => new TaskItem(task.Id, task.Title, task.Notes, task.Done, task.CreatedAt, task.OwnerId),
                static task => task.Id,
                searchQuery,
                pageQuery,
                cancellationToken: cancellationToken);
    }

    public async Task<CursorPage<TaskItem>> GetCursorPageAsync(
        CursorQuery query,
        IKernCursorCodec cursorCodec,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(cursorCodec);

        string sort = TaskPagination.NormalizeSort(query.Sort);
        IQueryable<TaskEntity> baseQuery = _dbContext.Tasks.AsNoTracking();

        CursorPage<TaskEntity> page = sort switch
        {
            TaskPagination.SortTitle => await baseQuery.CursorPaginateAsync(
                query,
                sort,
                static task => task.Title,
                static task => task.Id,
                cursorCodec,
                TaskPagination.CursorPurpose,
                cancellationToken),
            TaskPagination.SortCreatedAt => await baseQuery.CursorPaginateAsync(
                query,
                sort,
                static task => task.CreatedAt,
                static task => task.Id,
                cursorCodec,
                TaskPagination.CursorPurpose,
                cancellationToken),
            TaskPagination.SortDone => await baseQuery.CursorPaginateAsync(
                query,
                sort,
                static task => task.Done,
                static task => task.Id,
                cursorCodec,
                TaskPagination.CursorPurpose,
                cancellationToken),
            _ => await baseQuery.CursorPaginateAsync(
                query,
                TaskPagination.SortId,
                static task => task.Id,
                static task => task.Id,
                cursorCodec,
                TaskPagination.CursorPurpose,
                cancellationToken),
        };

        return page.Map(static task => new TaskItem(task.Id, task.Title, task.Notes, task.Done, task.CreatedAt, task.OwnerId));
    }

    public Task<TaskItem?> GetByIdAsync(int id, CancellationToken cancellationToken) =>
        _dbContext.Tasks
            .AsNoTracking()
            .Where(task => task.Id == id)
            .Select(static task => new TaskItem(task.Id, task.Title, task.Notes, task.Done, task.CreatedAt, task.OwnerId))
            .FirstOrDefaultAsync(cancellationToken);

    public Task<int> CountAsync(CancellationToken cancellationToken) =>
        _dbContext.Tasks
            .AsNoTracking()
            .CountAsync(cancellationToken);

    public async Task<TaskItem> AddAsync(string title, string? notes, CancellationToken cancellationToken, string? ownerId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);

        TaskEntity entity = new()
        {
            Title = title.Trim(),
            Notes = string.IsNullOrWhiteSpace(notes) ? string.Empty : notes.Trim(),
            Done = false,
            CreatedAt = _timeProvider.GetUtcNow(),
            OwnerId = string.IsNullOrWhiteSpace(ownerId) ? null : ownerId.Trim(),
        };

        _dbContext.Tasks.Add(entity);
        await _dbContext.SaveChangesAsync(cancellationToken);

        return new TaskItem(entity.Id, entity.Title, entity.Notes, entity.Done, entity.CreatedAt, entity.OwnerId);
    }

    public async Task<TaskItem?> PatchAsync(
        int id,
        Sometimes<string> title,
        Sometimes<string?> notes,
        Sometimes<bool> done,
        CancellationToken cancellationToken)
    {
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

        TaskEntity? entity = await _dbContext.Tasks
            .FirstOrDefaultAsync(task => task.Id == id, cancellationToken);

        if (entity is null)
        {
            return null;
        }

        if (title.IsPresent)
        {
            entity.Title = normalizedTitle!;
        }

        if (notes.IsPresent)
        {
            entity.Notes = normalizedNotes!;
        }

        if (done.IsPresent)
        {
            entity.Done = done.Value;
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
        return new TaskItem(entity.Id, entity.Title, entity.Notes, entity.Done, entity.CreatedAt, entity.OwnerId);
    }

    public async Task<bool> ToggleAsync(int id, CancellationToken cancellationToken)
    {
        TaskEntity? entity = await _dbContext.Tasks
            .FirstOrDefaultAsync(task => task.Id == id, cancellationToken);

        if (entity is null)
        {
            return false;
        }

        entity.Done = !entity.Done;
        await _dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> DeleteAsync(int id, CancellationToken cancellationToken)
    {
        TaskEntity? entity = await _dbContext.Tasks
            .FirstOrDefaultAsync(task => task.Id == id, cancellationToken);

        if (entity is null)
        {
            return false;
        }

        _dbContext.Tasks.Remove(entity);
        await _dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }
}
