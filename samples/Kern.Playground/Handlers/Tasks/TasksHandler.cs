using Kern.Core.Pagination;
using Kern.Inertia;
using Kern.Jobs;
using Kern.Playground.Jobs;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Kern.Realtime;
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
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(cursorCodec);

        if (!TaskListRequestParser.TryParse(
            httpContext.Request.Query,
            cursorCodec,
            out ParsedTaskListRequest? parsed,
            out IResult? problemResult) ||
            parsed is null)
        {
            return problemResult!;
        }

        Paginated<TaskItem>? offsetPage = null;
        CursorPage<TaskItem>? cursorPage = null;

        if (string.Equals(parsed.Mode, TaskListRequestParser.CursorMode, StringComparison.Ordinal) &&
            parsed.CursorQuery is not null)
        {
            cursorPage = await repository.GetCursorPageAsync(parsed.CursorQuery, cursorCodec, cancellationToken);
        }
        else if (parsed.PageQuery is not null)
        {
            offsetPage = await repository.GetPageAsync(parsed.PageQuery, cancellationToken);
        }

        TaskListQueryProps queryProps = new(
            parsed.Mode,
            parsed.Sort,
            TaskPagination.DirectionToken(parsed.Direction),
            parsed.PerPage);

        return Kern.Inertia.Inertia.Render(
            "Tasks",
            new InertiaProps
            {
                ["tasks"] = Kern.Inertia.Inertia.Always(offsetPage).Live("tasks"),
                ["cursorTasks"] = Kern.Inertia.Inertia.Always(cursorPage).Live("tasks"),
                ["query"] = queryProps,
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
        CreateTaskRequest request,
        ITaskRepository repository,
        HybridCache cache,
        IKernQueue queue,
        IKernBroadcaster broadcaster,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(broadcaster);

        TaskItem task = await repository.AddAsync(request.Title, request.Notes, cancellationToken);
        await TaskStatsCache.InvalidateAsync(cache, cancellationToken);
        _ = await queue.DispatchAsync(new AuditTaskCreatedJob(task.Id, task.Title), cancellationToken: cancellationToken);
        await broadcaster.InvalidateAsync("tasks", cancellationToken);
        return Results.Redirect("/tasks");
    }

    private static string[] GetTips() =>
    [
        "Deferred props load right after the initial page transition without blocking first paint.",
        "Optional props are omitted until explicitly requested via partial reload.",
        "Unknown JSON fields are rejected because JsonUnmappedMemberHandling.Disallow is enabled.",
    ];
}
