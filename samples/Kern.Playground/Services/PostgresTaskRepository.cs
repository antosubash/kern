using Kern.Core;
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
            .Select(static task => new TaskItem(task.Id, task.Title, task.Notes, task.Done, task.CreatedAt))
            .ToListAsync(cancellationToken);

        return tasks;
    }

    public Task<int> CountAsync(CancellationToken cancellationToken) =>
        _dbContext.Tasks
            .AsNoTracking()
            .CountAsync(cancellationToken);

    public async Task<TaskItem> AddAsync(string title, string? notes, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);

        TaskEntity entity = new()
        {
            Title = title.Trim(),
            Notes = string.IsNullOrWhiteSpace(notes) ? string.Empty : notes.Trim(),
            Done = false,
            CreatedAt = _timeProvider.GetUtcNow(),
        };

        _dbContext.Tasks.Add(entity);
        await _dbContext.SaveChangesAsync(cancellationToken);

        return new TaskItem(entity.Id, entity.Title, entity.Notes, entity.Done, entity.CreatedAt);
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
        return new TaskItem(entity.Id, entity.Title, entity.Notes, entity.Done, entity.CreatedAt);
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
}
