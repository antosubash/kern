using Kern.Core;
using Kern.Playground.Models;

namespace Kern.Playground.Services;

public interface ITaskRepository
{
    Task<IReadOnlyList<TaskItem>> GetAllAsync(CancellationToken cancellationToken);

    Task<int> CountAsync(CancellationToken cancellationToken);

    Task<TaskItem> AddAsync(string title, string? notes, CancellationToken cancellationToken);

    Task<TaskItem?> PatchAsync(
        int id,
        Sometimes<string> title,
        Sometimes<string?> notes,
        Sometimes<bool> done,
        CancellationToken cancellationToken);

    Task<bool> ToggleAsync(int id, CancellationToken cancellationToken);
}
