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
