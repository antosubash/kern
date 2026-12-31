using Kern.Core;
using Kern.Core.Pagination;
using Kern.Core.Search;
using Kern.Playground.Models;

namespace Kern.Playground.Services;

public static class TaskPagination
{
    public const string CursorPurpose = "playground.tasks.v1";
    public const string SortId = "id";
    public const string SortTitle = "title";
    public const string SortCreatedAt = "createdAt";
    public const string SortDone = "done";
    public const int DefaultPerPage = 10;
    public const int MaxPerPage = 50;

    public static readonly string[] AllowedSortFields = [SortId, SortTitle, SortCreatedAt, SortDone];

    public static PaginationQueryOptions CreatePageOptions() => new()
    {
        DefaultPerPage = DefaultPerPage,
        MaxPerPage = MaxPerPage,
        DefaultSort = SortId,
        DefaultDirection = SortDirection.Ascending,
        AllowedSortFields = AllowedSortFields,
        AllowedExtraParameters = ["mode"],
    };

    public static string NormalizeSort(string? sort)
    {
        if (string.IsNullOrWhiteSpace(sort))
        {
            return SortId;
        }

        foreach (string allowed in AllowedSortFields)
        {
            if (string.Equals(allowed, sort, StringComparison.OrdinalIgnoreCase))
            {
                return allowed;
            }
        }

        throw new ArgumentException($"Unknown task sort field '{sort}'.", nameof(sort));
    }

    public static string DirectionToken(SortDirection direction) =>
        direction == SortDirection.Descending ? "desc" : "asc";
}

public static class TaskSearch
{
    public static SearchQueryOptions CreateSearchOptions(bool requireQuery = true, IReadOnlyList<string>? extraParameters = null) => new()
    {
        DefaultConfig = SearchDefaults.DefaultConfig,
        AllowedConfigs = SearchDefaults.DefaultAllowedConfigs,
        MaxQueryLength = SearchDefaults.DefaultMaxQueryLength,
        RequireQuery = requireQuery,
        Pagination = new PaginationQueryOptions
        {
            DefaultPerPage = TaskPagination.DefaultPerPage,
            MaxPerPage = TaskPagination.MaxPerPage,
            DefaultSort = SearchDefaults.SortRank,
            DefaultDirection = SortDirection.Descending,
            AllowedSortFields = [SearchDefaults.SortRank],
        },
        AllowedExtraParameters = extraParameters ?? [],
    };
}

public interface ITaskRepository
{
    Task<IReadOnlyList<TaskItem>> GetAllAsync(CancellationToken cancellationToken);

    Task<Paginated<TaskItem>> GetPageAsync(PageQuery query, CancellationToken cancellationToken);

    Task<Paginated<SearchHit<TaskItem>>> SearchAsync(
        SearchQuery searchQuery,
        PageQuery pageQuery,
        CancellationToken cancellationToken);

    Task<CursorPage<TaskItem>> GetCursorPageAsync(
        CursorQuery query,
        IKernCursorCodec cursorCodec,
        CancellationToken cancellationToken);

    Task<TaskItem?> GetByIdAsync(int id, CancellationToken cancellationToken);

    Task<int> CountAsync(CancellationToken cancellationToken);

    Task<TaskItem> AddAsync(string title, string? notes, CancellationToken cancellationToken, string? ownerId = null);

    Task<TaskItem?> PatchAsync(
        int id,
        Sometimes<string> title,
        Sometimes<string?> notes,
        Sometimes<bool> done,
        CancellationToken cancellationToken);

    Task<bool> ToggleAsync(int id, CancellationToken cancellationToken);

    Task<bool> DeleteAsync(int id, CancellationToken cancellationToken);
}
