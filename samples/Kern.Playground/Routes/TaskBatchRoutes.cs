using Kern.Jobs.Batches;
using Kern.Playground.Jobs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kern.Playground.Routes;

public static class TaskBatchRoutes
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        routes.MapPost(
            "/tasks/summarize-batch",
            static async (
                IKernJobBatches batches,
                CancellationToken cancellationToken) =>
            {
                JobBatchProgress progress = await batches
                    .Chain("task-summary-chain")
                    .Add(new AuditTaskCreatedJob(0, "Batch summary requested"))
                    .Add(new SummarizeTasksJob("batch"))
                    .Then(new AuditTaskCreatedJob(0, "Batch summary completed"))
                    .DispatchAsync(cancellationToken);

                return Results.Accepted($"/api/batches/{progress.BatchId}", progress);
            })
            .WithName("api.tasks.summarize-batch");

        routes.MapGet(
            "/batches/{batchId:guid}",
            static async (
                Guid batchId,
                IKernJobBatches batches,
                CancellationToken cancellationToken) =>
            {
                JobBatchProgress? progress = await batches.GetProgressAsync(batchId, cancellationToken);
                return progress is null ? Results.NotFound() : TypedResults.Ok(progress);
            })
            .WithName("api.batches.show");
    }
}
