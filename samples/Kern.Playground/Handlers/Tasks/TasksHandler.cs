using Kern.Inertia;
using Kern.Jobs;
using Kern.Playground.Jobs;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Playground.Handlers.Tasks;

public static class TasksHandler
{
    public static async Task<IResult> Index(
        HttpContext httpContext,
        ITaskRepository repository,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(repository);

        IReadOnlyList<TaskItem> tasks = await repository.GetAllAsync(cancellationToken);

        return Kern.Inertia.Inertia.Render(
            "Tasks",
            new InertiaProps
            {
                ["tasks"] = Kern.Inertia.Inertia.Always(tasks),
                ["stats"] = Kern.Inertia.Inertia.Defer(
                    static async (ctx, ct) =>
                    {
                        ITaskRepository scopedRepository = ctx.RequestServices.GetRequiredService<ITaskRepository>();
                        return await ComputeStatsAsync(scopedRepository, ct);
                    }),
                ["tips"] = Kern.Inertia.Inertia.Optional(GetTips),
                ["summary"] = Kern.Inertia.Inertia.Lazy(
                    static async (ctx, ct) =>
                    {
                        ITaskRepository scopedRepository = ctx.RequestServices.GetRequiredService<ITaskRepository>();
                        int count = await scopedRepository.CountAsync(ct);
                        return (object?)$"{count} total tasks";
                    }),
            });
    }

    // Input validation runs via ASP.NET Core AddValidation() + JsonUnmappedMemberHandling.Disallow
    // configured by KernApp.Build, returning HTTP 400 ValidationProblemDetails on invalid payloads.
    public static async Task<IResult> Store(
        CreateTaskRequest request,
        ITaskRepository repository,
        IKernQueue queue,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(queue);

        TaskItem task = await repository.AddAsync(request.Title, request.Notes, cancellationToken);
        _ = await queue.DispatchAsync(new AuditTaskCreatedJob(task.Id, task.Title), cancellationToken: cancellationToken);
        return Results.Redirect("/tasks");
    }

    private static async Task<object?> ComputeStatsAsync(
        ITaskRepository repository,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<TaskItem> items = await repository.GetAllAsync(cancellationToken);
        int completed = 0;
        foreach (TaskItem item in items)
        {
            if (item.Done)
            {
                completed++;
            }
        }

        int pending = items.Count - completed;
        return new TaskStats(items.Count, completed, pending);
    }

    private static string[] GetTips() =>
    [
        "Deferred props load right after the initial page transition without blocking first paint.",
        "Optional props are omitted until explicitly requested via partial reload.",
        "Unknown JSON fields are rejected because JsonUnmappedMemberHandling.Disallow is enabled.",
    ];
}
