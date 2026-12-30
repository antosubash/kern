using Kern.Core.Idempotency;
using Kern.Core.Pagination;
using Kern.Jobs.Workflows;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Kern.Playground.Workflows;
using Kern.Realtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Hybrid;

namespace Kern.Playground.Routes;

public static class TaskRoutes
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        routes.MapGet(
            "/tasks",
            static async (
                HttpContext httpContext,
                ITaskRepository repository,
                IKernCursorCodec cursorCodec,
                CancellationToken cancellationToken) =>
            {
                IQueryCollection query = httpContext.Request.Query;
                if (query.Count == 0)
                {
                    return TypedResults.Ok(await repository.GetAllAsync(cancellationToken));
                }

                if (!TaskListRequestParser.TryParse(
                    query,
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
                    CursorPage<TaskItem> cursorPage = await repository.GetCursorPageAsync(
                        parsed.CursorQuery,
                        cursorCodec,
                        cancellationToken);
                    return TypedResults.Ok(cursorPage);
                }

                Paginated<TaskItem> paginated = await repository.GetPageAsync(
                    parsed.PageQuery!,
                    cancellationToken);
                return TypedResults.Ok(paginated);
            })
            .WithName("api.tasks.index");

        routes.MapGet(
            "/tasks/stats",
            static async (
                HybridCache cache,
                ITaskRepository repository,
                CancellationToken cancellationToken) =>
                TypedResults.Ok(await TaskStatsCache.GetAsync(cache, repository, cancellationToken)))
            .WithName("api.tasks.stats");

        routes.MapPost(
            "/tasks",
            static async (
                CreateTaskRequest request,
                ITaskOutboxWriter taskWriter,
                CancellationToken cancellationToken) =>
            {
                TaskItem task = await taskWriter.CreateAsync(request.Title, request.Notes, cancellationToken);
                return TypedResults.Created($"/api/tasks/{task.Id}", task);
            })
            .RequireIdempotency()
            .WithName("api.tasks.store");

        routes.MapPatch(
            "/tasks/{id:int}",
            static async (
                int id,
                PatchTaskRequest request,
                ITaskRepository repository,
                HybridCache cache,
                IKernBroadcaster broadcaster,
                CancellationToken cancellationToken) =>
            {
                TaskItem? updated = await repository.PatchAsync(
                    id,
                    request.Title,
                    request.Notes,
                    request.Done,
                    cancellationToken);

                if (updated is null)
                {
                    return Results.NotFound();
                }

                await TaskStatsCache.InvalidateAsync(cache, cancellationToken);
                await broadcaster.InvalidateAsync("tasks", cancellationToken);
                return TypedResults.Ok(updated);
            })
            .WithName("api.tasks.update");

        routes.MapPost(
            "/tasks/{id:int}/approval",
            static async (
                int id,
                ITaskRepository repository,
                IKernWorkflowEngine workflows,
                CancellationToken cancellationToken) =>
            {
                IReadOnlyList<TaskItem> tasks = await repository.GetAllAsync(cancellationToken);
                TaskItem? task = tasks.FirstOrDefault(item => item.Id == id);
                if (task is null)
                {
                    return Results.NotFound();
                }

                WorkflowStartResult result = await workflows.StartAsync(
                    new TaskApprovalWorkflow(task.Id, task.Title),
                    new WorkflowStartOptions { DeduplicationKey = $"task-approval:{task.Id}" },
                    cancellationToken);

                return Results.Accepted(
                    $"/api/workflows/{result.RunId}",
                    new { runId = result.RunId, created = result.Created });
            })
            .WithName("api.tasks.approval");
    }
}
