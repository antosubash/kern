using System.Globalization;
using System.Security.Claims;
using Kern.Core.Audit;
using Kern.Core.Http;
using Kern.Core.Idempotency;
using Kern.Core.Pagination;
using Kern.Core.Search;
using Kern.Core.Signing;
using Kern.Core.Webhooks;
using Kern.Data.Conventions;
using Kern.Jobs.Workflows;
using Kern.Playground.Authorization;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Kern.Playground.Workflows;
using Kern.Realtime;
using Microsoft.AspNetCore.Authorization;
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
            .WithName("api.tasks.index")
            .WithTags("Tasks")
            .WithSummary("List tasks (full list, offset page, or cursor page)")
            .Produces<IReadOnlyList<TaskItem>>(StatusCodes.Status200OK)
            .ProducesValidationProblem();

        routes.MapGet(
            "/tasks/search",
            static async (
                HttpContext httpContext,
                ITaskRepository repository,
                CancellationToken cancellationToken) =>
            {
                SearchParseResult<PagedSearchQuery> parsed = SearchQueryParser.ParsePaged(
                    httpContext.Request.Query,
                    TaskSearch.CreateSearchOptions());
                if (!parsed.IsValid || parsed.Value is null)
                {
                    return parsed.ToProblemResult();
                }

                Paginated<SearchHit<TaskItem>> results = await repository.SearchAsync(
                    parsed.Value.Search,
                    parsed.Value.Page,
                    cancellationToken);
                return TypedResults.Ok(results);
            })
            .WithName("api.tasks.search")
            .WithTags("Tasks")
            .WithSummary("Full-text search tasks")
            .Produces<Paginated<SearchHit<TaskItem>>>(StatusCodes.Status200OK)
            .ProducesValidationProblem();

        routes.MapGet(
            "/tasks/stats",
            static async (
                HybridCache cache,
                ITaskRepository repository,
                CancellationToken cancellationToken) =>
                TypedResults.Ok(await TaskStatsCache.GetAsync(cache, repository, cancellationToken)))
            .CacheOutput(static policy => policy.Expire(TimeSpan.FromSeconds(30)).Tag("task-stats"))
            .WithWeakETag()
            .WithName("api.tasks.stats")
            .WithTags("Tasks")
            .WithSummary("Get cached task statistics")
            .Produces<TaskStats>(StatusCodes.Status200OK);

        routes.MapGet(
            "/tasks/export.csv",
            static async (ITaskRepository repository, CancellationToken cancellationToken) =>
            {
                IReadOnlyList<TaskItem> tasks = await repository.GetAllAsync(cancellationToken);
                Kern.Core.Exports.KernExportColumn<TaskItem>[] columns =
                [
                    new("Id", static t => t.Id.ToString(CultureInfo.InvariantCulture)),
                    new("Title", static t => t.Title),
                    new("Notes", static t => t.Notes),
                    new("Done", static t => t.Done ? "true" : "false"),
                    new("CreatedAt", static t => t.CreatedAt.ToString("O", CultureInfo.InvariantCulture)),
                ];
                return Kern.Core.Exports.KernExportResults.Csv(tasks, columns, "tasks.csv");
            })
            .WithName("api.tasks.export.csv")
            .WithTags("Tasks")
            .WithSummary("Stream all tasks as formula-safe CSV")
            .Produces(StatusCodes.Status200OK, contentType: "text/csv");

        routes.MapGet(
            "/tasks/export.ndjson",
            static async (ITaskRepository repository, CancellationToken cancellationToken) =>
            {
                IReadOnlyList<TaskItem> tasks = await repository.GetAllAsync(cancellationToken);
                return Kern.Core.Exports.KernExportResults.Ndjson(tasks, "tasks.ndjson");
            })
            .WithName("api.tasks.export.ndjson")
            .WithTags("Tasks")
            .WithSummary("Stream all tasks as NDJSON")
            .Produces(StatusCodes.Status200OK, contentType: "application/x-ndjson");

        routes.MapPost(
            "/tasks",
            static async (
                HttpContext httpContext,
                CreateTaskRequest request,
                ITaskOutboxWriter taskWriter,
                IKernAuditLog auditLog,
                CancellationToken cancellationToken) =>
            {
                string? ownerId = httpContext.User.Identity?.IsAuthenticated == true
                    ? httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)
                    : null;
                TaskItem task = await taskWriter.CreateAsync(request.Title, request.Notes, cancellationToken, ownerId);
                Microsoft.AspNetCore.OutputCaching.IOutputCacheStore? outputCache =
                    httpContext.RequestServices.GetService<Microsoft.AspNetCore.OutputCaching.IOutputCacheStore>();
                if (outputCache is not null)
                {
                    await outputCache.EvictByTagAsync("task-stats", cancellationToken);
                }

                await auditLog.RecordAsync(
                    new AuditEventInput
                    {
                        Action = "task.created",
                        ActorType = ownerId is null ? AuditActorType.Anonymous : AuditActorType.User,
                        ActorId = ownerId,
                        ResourceType = "task",
                        ResourceId = task.Id.ToString(CultureInfo.InvariantCulture),
                        Outcome = AuditOutcome.Success,
                    },
                    cancellationToken);
                return TypedResults.Created($"/api/tasks/{task.Id}", task);
            })
            .RequireIdempotency()
            .WithName("api.tasks.store")
            .WithTags("Tasks")
            .WithSummary("Create a new task")
            .Produces<TaskItem>(StatusCodes.Status201Created)
            .ProducesValidationProblem();

        routes.MapPatch(
            "/tasks/{id:int}",
            static async (
                int id,
                PatchTaskRequest request,
                HttpContext httpContext,
                ITaskRepository repository,
                IAuthorizationService authorizationService,
                HybridCache cache,
                IKernBroadcaster broadcaster,
                IKernWebhookDispatcher webhooks,
                CancellationToken cancellationToken) =>
            {
                TaskItem? existing = await repository.GetByIdAsync(id, cancellationToken);
                if (existing is null)
                {
                    return Results.NotFound();
                }

                AuthorizationResult authResult = await authorizationService.AuthorizeAsync(
                    httpContext.User,
                    existing,
                    TaskPolicies.Edit);
                if (!authResult.Succeeded)
                {
                    return Results.Forbid();
                }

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
                if (httpContext.RequestServices.GetService<Microsoft.AspNetCore.OutputCaching.IOutputCacheStore>() is { } patchOutputCache)
                {
                    await patchOutputCache.EvictByTagAsync("task-stats", cancellationToken);
                }

                await broadcaster.InvalidateAsync("tasks", cancellationToken);

                if (!existing.Done && updated.Done)
                {
                    _ = await webhooks.DispatchAsync(
                        "task.completed",
                        new { taskId = updated.Id, title = updated.Title, completed = true },
                        dedupKey: $"task-completed:{updated.Id}",
                        cancellationToken: cancellationToken);
                }

                return TypedResults.Ok(updated);
            })
            .RequireAuthorization()
            .HandleConcurrencyConflicts("task")
            .WithName("api.tasks.update")
            .WithTags("Tasks")
            .WithSummary("Partially update a task (omitted fields stay unchanged; explicit null clears notes)")
            .Produces<TaskItem>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesValidationProblem();

        routes.MapDelete(
            "/tasks/{id:int}",
            static async (
                int id,
                HttpContext httpContext,
                ITaskRepository repository,
                IAuthorizationService authorizationService,
                HybridCache cache,
                IKernBroadcaster broadcaster,
                CancellationToken cancellationToken) =>
            {
                TaskItem? existing = await repository.GetByIdAsync(id, cancellationToken);
                if (existing is null)
                {
                    return Results.NotFound();
                }

                AuthorizationResult authResult = await authorizationService.AuthorizeAsync(
                    httpContext.User,
                    existing,
                    TaskPolicies.Delete);
                if (!authResult.Succeeded)
                {
                    return Results.Forbid();
                }

                bool deleted = await repository.DeleteAsync(id, cancellationToken);
                if (!deleted)
                {
                    return Results.NotFound();
                }

                await TaskStatsCache.InvalidateAsync(cache, cancellationToken);
                if (httpContext.RequestServices.GetService<Microsoft.AspNetCore.OutputCaching.IOutputCacheStore>() is { } deleteOutputCache)
                {
                    await deleteOutputCache.EvictByTagAsync("task-stats", cancellationToken);
                }

                await broadcaster.InvalidateAsync("tasks", cancellationToken);
                return TypedResults.NoContent();
            })
            .RequireAuthorization()
            .WithName("api.tasks.delete")
            .WithTags("Tasks")
            .WithSummary("Delete a task")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status404NotFound);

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
            .WithName("api.tasks.approval")
            .WithTags("Tasks")
            .WithSummary("Start a durable approval workflow for a task")
            .Produces(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status404NotFound);

        routes.MapPost(
            "/tasks/{id:int}/share",
            static async (
                int id,
                ITaskRepository repository,
                Kern.Core.Signing.IKernUrlSigner urlSigner,
                TimeProvider timeProvider,
                CancellationToken cancellationToken) =>
            {
                IReadOnlyList<TaskItem> tasks = await repository.GetAllAsync(cancellationToken);
                TaskItem? task = tasks.FirstOrDefault(item => item.Id == id);
                if (task is null)
                {
                    return Results.NotFound();
                }

                DateTimeOffset expiresAt = timeProvider.GetUtcNow().AddMinutes(15);
                string signedUrl = urlSigner.SignPath(
                    $"/api/tasks/{task.Id}/shared",
                    expiresAt);

                return Results.Ok(new { url = signedUrl, expiresAt });
            })
            .WithName("api.tasks.share")
            .WithTags("Tasks")
            .WithSummary("Generate a temporary signed share URL for a task")
            .Produces(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status404NotFound);

        routes.MapGet(
            "/tasks/{id:int}/shared",
            static async (
                int id,
                ITaskRepository repository,
                CancellationToken cancellationToken) =>
            {
                IReadOnlyList<TaskItem> tasks = await repository.GetAllAsync(cancellationToken);
                TaskItem? task = tasks.FirstOrDefault(item => item.Id == id);
                return task is null ? Results.NotFound() : TypedResults.Ok(task);
            })
            .RequireValidSignature()
            .WithName("api.tasks.shared")
            .WithTags("Tasks")
            .WithSummary("Read a task via a valid temporary signed share URL")
            .Produces<TaskItem>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .Produces(StatusCodes.Status404NotFound);
    }
}
