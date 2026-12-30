using Kern.Jobs;
using Kern.Jobs.Workflows;
using Kern.Mail;
using Kern.Playground.Components.Mail;
using Kern.Playground.Jobs;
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
            static async (ITaskRepository repository, CancellationToken cancellationToken) =>
                TypedResults.Ok(await repository.GetAllAsync(cancellationToken)))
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
                ITaskRepository repository,
                HybridCache cache,
                IKernQueue queue,
                IKernMailer mailer,
                IKernBroadcaster broadcaster,
                CancellationToken cancellationToken) =>
            {
                TaskItem task = await repository.AddAsync(request.Title, request.Notes, cancellationToken);
                await TaskStatsCache.InvalidateAsync(cache, cancellationToken);
                _ = await queue.DispatchAsync(new AuditTaskCreatedJob(task.Id, task.Title), cancellationToken: cancellationToken);
                string safeTitle = task.Title.Replace('\r', ' ').Replace('\n', ' ');
                _ = await mailer.SendTemplateAsync<TaskCreatedEmail>(
                    new KernMailTemplateMessage
                    {
                        To = [new KernMailAddress("tasks@kern.playground.local", "Playground Team")],
                        Subject = $"New task created: {safeTitle}",
                    },
                    new Dictionary<string, object?>
                    {
                        ["TaskId"] = task.Id,
                        ["TaskTitle"] = task.Title,
                        ["Notes"] = task.Notes,
                    },
                    cancellationToken: cancellationToken);
                await broadcaster.InvalidateAsync("tasks", cancellationToken);
                return TypedResults.Created($"/api/tasks/{task.Id}", task);
            })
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
