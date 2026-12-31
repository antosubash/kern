using System.Globalization;
using System.Security.Claims;
using Kern.Core.Pagination;
using Kern.Core.Search;
using Kern.Inertia;
using Kern.Jobs;
using Kern.Playground.Authorization;
using Kern.Playground.Jobs;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Kern.Realtime;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Playground.Handlers.Tasks;

public static class TasksHandler
{
    public static async Task<IResult> Index(
        HttpContext httpContext,
        ITaskRepository repository,
        IKernCursorCodec cursorCodec,
        IAuthorizationService authorizationService,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(cursorCodec);
        ArgumentNullException.ThrowIfNull(authorizationService);

        Paginated<TaskItem>? offsetPage = null;
        CursorPage<TaskItem>? cursorPage = null;
        Paginated<SearchHit<TaskItem>>? searchResults = null;
        string? activeSearchQuery = null;
        TaskListQueryProps queryProps;
        IReadOnlyList<TaskItem> visibleItems;

        if (SearchQueryParser.HasSearchParameters(httpContext.Request.Query))
        {
            SearchParseResult<PagedSearchQuery> searchParsed = SearchQueryParser.ParsePaged(
                httpContext.Request.Query,
                TaskSearch.CreateSearchOptions());
            if (!searchParsed.IsValid || searchParsed.Value is null)
            {
                return searchParsed.ToProblemResult();
            }

            activeSearchQuery = searchParsed.Value.Search.Query;
            searchResults = await repository.SearchAsync(
                searchParsed.Value.Search,
                searchParsed.Value.Page,
                cancellationToken);
            visibleItems = searchResults.Items.Select(static hit => hit.Item).ToArray();
            queryProps = new TaskListQueryProps(
                TaskListRequestParser.OffsetMode,
                searchParsed.Value.Page.Sort ?? SearchDefaults.SortRank,
                TaskPagination.DirectionToken(searchParsed.Value.Page.Direction),
                searchParsed.Value.Page.PerPage);
        }
        else
        {
            if (!TaskListRequestParser.TryParse(
                httpContext.Request.Query,
                cursorCodec,
                out ParsedTaskListRequest? parsed,
                out IResult? problemResult) ||
                parsed is null)
            {
                return problemResult!;
            }

            if (string.Equals(parsed.Mode, TaskListRequestParser.CursorMode, StringComparison.Ordinal) &&
                parsed.CursorQuery is not null)
            {
                cursorPage = await repository.GetCursorPageAsync(parsed.CursorQuery, cursorCodec, cancellationToken);
            }
            else if (parsed.PageQuery is not null)
            {
                offsetPage = await repository.GetPageAsync(parsed.PageQuery, cancellationToken);
            }

            visibleItems = cursorPage?.Items ?? offsetPage?.Items ?? [];
            queryProps = new TaskListQueryProps(
                parsed.Mode,
                parsed.Sort,
                TaskPagination.DirectionToken(parsed.Direction),
                parsed.PerPage);
        }

        Dictionary<string, TaskCapabilities> taskCan = new(visibleItems.Count, StringComparer.Ordinal);
        foreach (TaskItem item in visibleItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AuthorizationResult editResult = await authorizationService.AuthorizeAsync(httpContext.User, item, TaskPolicies.Edit);
            AuthorizationResult deleteResult = await authorizationService.AuthorizeAsync(httpContext.User, item, TaskPolicies.Delete);
            taskCan[item.Id.ToString(CultureInfo.InvariantCulture)] = new TaskCapabilities(editResult.Succeeded, deleteResult.Succeeded);
        }

        return Kern.Inertia.Inertia.Render(
            "Tasks",
            new InertiaProps
            {
                ["tasks"] = Kern.Inertia.Inertia.Always(offsetPage).Live("tasks"),
                ["cursorTasks"] = Kern.Inertia.Inertia.Always(cursorPage).Live("tasks"),
                ["query"] = queryProps,
                ["searchQuery"] = activeSearchQuery,
                ["searchResults"] = Kern.Inertia.Inertia.Always(searchResults).Live("tasks"),
                ["can"] = Kern.Inertia.Inertia.Can(new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["create"] = TaskPolicies.Create,
                }),
                ["taskCan"] = taskCan,
                ["stats"] = Kern.Inertia.Inertia.Defer(
                    static async (ctx, ct) =>
                    {
                        ITaskRepository scopedRepository = ctx.RequestServices.GetRequiredService<ITaskRepository>();
                        HybridCache cache = ctx.RequestServices.GetRequiredService<HybridCache>();
                        return await TaskStatsCache.GetAsync(cache, scopedRepository, ct);
                    }).Live("tasks"),
                ["tips"] = Kern.Inertia.Inertia.Optional(GetTips),
                ["summary"] = Kern.Inertia.Inertia.Lazy(
                    static async (ctx, ct) =>
                    {
                        ITaskRepository scopedRepository = ctx.RequestServices.GetRequiredService<ITaskRepository>();
                        int count = await scopedRepository.CountAsync(ct);
                        return (object?)$"{count} total tasks";
                    }).Live("tasks"),
            });
    }

    // Input validation runs via ASP.NET Core AddValidation() + JsonUnmappedMemberHandling.Disallow
    // configured by KernApp.Build, returning HTTP 400 ValidationProblemDetails on invalid payloads.
    public static async Task<IResult> Store(
        HttpContext httpContext,
        CreateTaskRequest request,
        ITaskRepository repository,
        HybridCache cache,
        IKernQueue queue,
        IKernBroadcaster broadcaster,
        Kern.Core.UI.IKernFlash flash,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(broadcaster);
        ArgumentNullException.ThrowIfNull(flash);

        string? ownerId = httpContext.User.Identity?.IsAuthenticated == true
            ? httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)
            : null;
        TaskItem task = await repository.AddAsync(request.Title, request.Notes, cancellationToken, ownerId);
        await TaskStatsCache.InvalidateAsync(cache, cancellationToken);
        _ = await queue.DispatchAsync(new AuditTaskCreatedJob(task.Id, task.Title), cancellationToken: cancellationToken);
        await broadcaster.InvalidateAsync("tasks", cancellationToken);
        flash.Success("Task created.");
        return Results.Redirect(Kern.Playground.Routes.AppRoutes.TasksIndex());
    }

    private static string[] GetTips() =>
    [
        "Deferred props load right after the initial page transition without blocking first paint.",
        "Optional props are omitted until explicitly requested via partial reload.",
        "Unknown JSON fields are rejected because JsonUnmappedMemberHandling.Disallow is enabled.",
    ];
}
