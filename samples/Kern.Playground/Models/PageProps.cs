using Kern.Core.Pagination;
using Kern.Core.Search;
using Kern.Inertia;

namespace Kern.Playground.Models;

[KernProps]
public sealed record RouteHighlight(string Pattern, string Label, string Summary);

[KernProps]
public sealed record HomeLinks(string Tasks, string Ssr, string ApiPing, string ApiTasks, string Health);

[KernProps]
public sealed record HomePageProps(
    string AppName,
    string Description,
    IReadOnlyList<RouteHighlight> Highlights,
    int TaskCount,
    HomeLinks Links);

[KernProps]
public sealed record TaskStats(int Total, int Completed, int Pending);

[KernProps]
public sealed record TaskListQueryProps(string Mode, string Sort, string Dir, int PerPage);

[KernProps]
public sealed record TaskCapabilities(bool Edit, bool Delete);

[KernProps]
public sealed record TasksPageProps(
    string AppName,
    int TaskCount,
    Paginated<TaskItem>? Tasks,
    CursorPage<TaskItem>? CursorTasks,
    TaskListQueryProps Query,
    TaskStats? Stats,
    IReadOnlyList<string>? Tips,
    string? Summary,
    [property: KernCan("create")] IReadOnlyDictionary<string, bool> Can,
    IReadOnlyDictionary<string, TaskCapabilities> TaskCan,
    string? SearchQuery,
    Paginated<SearchHit<TaskItem>>? SearchResults);

[KernProps]
public sealed record FeatureFlagsSharedProps(IReadOnlyList<string> Features);
