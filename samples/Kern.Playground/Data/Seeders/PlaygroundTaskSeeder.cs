using Kern.Data.Seeding;
using Kern.Playground.Models;
using Kern.Playground.Services;

namespace Kern.Playground.Data.Seeders;

/// <summary>
/// Idempotent development seeder ensuring starter demo tasks exist for local development and tests.
/// </summary>
public sealed class PlaygroundTaskSeeder : IKernSeeder
{
    private static readonly (string Title, string Notes)[] _demoTasks =
    [
        ("Review Kern startup validation", "Verify all package options report errors together."),
        ("Inspect db:seed idempotency", "Re-running db:seed never duplicates seeded tasks."),
    ];

    private readonly ITaskRepository _repository;

    public PlaygroundTaskSeeder(ITaskRepository repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        _repository = repository;
    }

    public string Name => "playground.tasks";

    public int Order => 10;

    public bool AllowInProduction => false;

    public async Task SeedAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<TaskItem> existing = await _repository.GetAllAsync(cancellationToken);
        HashSet<string> existingTitles = new(
            existing.Select(static t => t.Title),
            StringComparer.Ordinal);

        foreach ((string title, string notes) in _demoTasks)
        {
            if (existingTitles.Contains(title))
            {
                continue;
            }

            _ = await _repository.AddAsync(title, notes, cancellationToken);
        }
    }
}
