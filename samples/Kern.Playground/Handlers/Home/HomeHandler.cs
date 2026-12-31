using Kern.Inertia;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Microsoft.AspNetCore.Http;

namespace Kern.Playground.Handlers.Home;

public static class HomeHandler
{
    public static async Task<IResult> Show(ITaskRepository repository, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);

        int taskCount = await repository.CountAsync(cancellationToken);

        RouteHighlight[] highlights =
        [
            new RouteHighlight("GET /", "Inertia Home", "Overview of Kern wiring, routing, and dual rendering modes."),
            new RouteHighlight("GET /tasks", "Inertia Tasks", "Always, deferred, optional, and lazy props with a validated form."),
            new RouteHighlight("GET /ssr", "Blazor SSR", "Semantic HTML rendered server-side with zero JavaScript."),
            new RouteHighlight("GET /api/ping", "Minimal API", "Plain-text health benchmark endpoint returning pong."),
            new RouteHighlight("GET /api/tasks", "Tasks JSON API", "Read and create tasks with strict JSON validation."),
            new RouteHighlight("GET /up", "Liveness Probe", "Lightweight process liveness check with zero external I/O."),
            new RouteHighlight("GET /ready", "Readiness Probe", "Dependency readiness check returning redacted JSON status."),
        ];

        HomeLinks links = new(
            Tasks: "/tasks",
            Ssr: "/ssr",
            ApiPing: "/api/ping",
            ApiTasks: "/api/tasks",
            Health: "/up");

        return Kern.Inertia.Inertia.Render(
            "Home",
            new InertiaProps
            {
                ["appName"] = "Kern Playground",
                ["description"] = "A reference .NET 11 monolith combining single-file wiring, Inertia v3 + React 19, and zero-JS Blazor SSR.",
                ["highlights"] = highlights,
                ["taskCount"] = taskCount,
                ["links"] = links,
            });
    }
}
