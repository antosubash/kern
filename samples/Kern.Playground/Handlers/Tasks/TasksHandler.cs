using Kern.Inertia;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Microsoft.AspNetCore.Http;

namespace Kern.Playground.Handlers.Tasks;

public static class TasksHandler
{
    public static IResult Index(HttpContext httpContext, PlaygroundTaskStore store)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(store);

        return Kern.Inertia.Inertia.Render(
            "Tasks",
            new InertiaProps
            {
                ["tasks"] = Kern.Inertia.Inertia.Always(store.GetAll()),
                ["stats"] = Kern.Inertia.Inertia.Defer(() => ComputeStats(store)),
                ["tips"] = Kern.Inertia.Inertia.Optional(GetTips),
                ["summary"] = Kern.Inertia.Inertia.Lazy(() => $"{store.Count} total tasks"),
            });
    }

    // Input validation runs via ASP.NET Core AddValidation() + JsonUnmappedMemberHandling.Disallow
    // configured by KernApp.Build, returning HTTP 400 ValidationProblemDetails on invalid payloads.
    public static IResult Store(CreateTaskRequest request, PlaygroundTaskStore store)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(store);

        _ = store.Add(request.Title, request.Notes);
        return Results.Redirect("/tasks");
    }

    private static TaskStats ComputeStats(PlaygroundTaskStore store)
    {
        IReadOnlyList<TaskItem> items = store.GetAll();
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

    private sealed record TaskStats(int Total, int Completed, int Pending);
}
