using Kern.Inertia;
using Kern.Playground.Services;
using Microsoft.AspNetCore.Http;

namespace Kern.Playground.Handlers.Home;

public static class HomeHandler
{
    public static IResult Show(PlaygroundTaskStore store)
    {
        ArgumentNullException.ThrowIfNull(store);

        RouteHighlight[] highlights =
        [
            new RouteHighlight("GET /", "Inertia Home", "Overview of Kern wiring, routing, and dual rendering modes."),
            new RouteHighlight("GET /tasks", "Inertia Tasks", "Always, deferred, optional, and lazy props with a validated form."),
            new RouteHighlight("GET /ssr", "Blazor SSR", "Semantic HTML rendered server-side with zero JavaScript."),
            new RouteHighlight("GET /api/ping", "Minimal API", "Plain-text health benchmark endpoint returning pong."),
            new RouteHighlight("GET /api/tasks", "Tasks JSON API", "Read and create tasks with strict JSON validation."),
            new RouteHighlight("GET /up", "Health Check", "Built-in ASP.NET Core health check endpoint."),
        ];

        return Kern.Inertia.Inertia.Render(
            "Home",
            new InertiaProps
            {
                ["appName"] = "Kern Playground",
                ["description"] = "A reference .NET 11 monolith combining single-file wiring, Inertia v3 + React 19, and zero-JS Blazor SSR.",
                ["highlights"] = highlights,
                ["taskCount"] = store.Count,
                ["links"] = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["tasks"] = "/tasks",
                    ["ssr"] = "/ssr",
                    ["apiPing"] = "/api/ping",
                    ["apiTasks"] = "/api/tasks",
                    ["health"] = "/up",
                },
            });
    }

    private sealed record RouteHighlight(string Pattern, string Label, string Summary);
}
