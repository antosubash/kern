using Kern.Jobs;
using Kern.Jobs.Workflows;
using Kern.Playground.Jobs;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Kern.Playground.Workflows;
using Kern.Realtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kern.Playground.Routes;

public static class ApiRoutes
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        routes.MapGet("/ping", static () => "pong").WithName("api.ping");

        routes.MapGet(
            "/tasks",
            static async (ITaskRepository repository, CancellationToken cancellationToken) =>
                TypedResults.Ok(await repository.GetAllAsync(cancellationToken)))
            .WithName("api.tasks.index");

        routes.MapPost(
            "/tasks",
            static async (
                CreateTaskRequest request,
                ITaskRepository repository,
                IKernQueue queue,
                IKernBroadcaster broadcaster,
                CancellationToken cancellationToken) =>
            {
                TaskItem task = await repository.AddAsync(request.Title, request.Notes, cancellationToken);
                _ = await queue.DispatchAsync(new AuditTaskCreatedJob(task.Id, task.Title), cancellationToken: cancellationToken);
                await broadcaster.InvalidateAsync("tasks", cancellationToken);
                return TypedResults.Created($"/api/tasks/{task.Id}", task);
            })
            .WithName("api.tasks.store");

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

        routes.MapGet(
            "/workflows/{runId:guid}",
            static async (
                Guid runId,
                IKernWorkflowEngine workflows,
                CancellationToken cancellationToken) =>
            {
                WorkflowRunDetails? details = await workflows.GetDetailsAsync(runId, cancellationToken);
                if (details is null)
                {
                    return Results.NotFound();
                }

                // Omit raw step outputJson and token payloadJson so sensitive payloads are never leaked over HTTP.
                return Results.Ok(new
                {
                    run = new
                    {
                        runId = details.Run.RunId,
                        workflowName = details.Run.WorkflowName,
                        queue = details.Run.Queue,
                        status = details.Run.Status.ToString(),
                        version = details.Run.Version,
                        createdAt = details.Run.CreatedAt,
                        updatedAt = details.Run.UpdatedAt,
                        wakeAt = details.Run.WakeAt,
                        completedAt = details.Run.CompletedAt,
                        failureType = details.Run.FailureType,
                        failureMessage = details.Run.FailureMessage,
                    },
                    steps = details.Steps.Select(static step => new
                    {
                        sequence = step.Sequence,
                        stepKey = step.StepKey,
                        stepKind = step.StepKind,
                        completedAt = step.CompletedAt,
                    }),
                    tokens = details.Tokens.Select(static token => new
                    {
                        tokenId = token.TokenId,
                        sequence = token.Sequence,
                        stepKey = token.StepKey,
                        status = token.Status,
                        expiresAt = token.ExpiresAt,
                        createdAt = token.CreatedAt,
                        resolvedAt = token.ResolvedAt,
                    }),
                });
            })
            .WithName("api.workflows.show");

        routes.MapPost(
            "/workflows/tokens/{tokenId}",
            static async (
                string tokenId,
                TaskApprovalDecision decision,
                IKernWorkflowEngine workflows,
                CancellationToken cancellationToken) =>
            {
                WorkflowTokenResolveResult result = await workflows.ResolveTokenAsync(
                    tokenId,
                    decision,
                    cancellationToken);

                if (result.Resolved)
                {
                    return Results.Ok(new { resolved = true, runId = result.RunId });
                }

                if (result.FailureReason?.Contains("not found", StringComparison.OrdinalIgnoreCase) == true)
                {
                    return Results.NotFound(new
                    {
                        resolved = false,
                        runId = result.RunId,
                        reason = result.FailureReason,
                    });
                }

                return Results.Conflict(new
                {
                    resolved = false,
                    runId = result.RunId,
                    reason = result.FailureReason,
                });
            })
            .WithName("api.workflows.tokens.resolve");
    }
}
