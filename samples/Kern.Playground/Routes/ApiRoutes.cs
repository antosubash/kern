using Kern.Playground.Models;
using Kern.Playground.Services;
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
            static (PlaygroundTaskStore store) => TypedResults.Ok(store.GetAll()))
            .WithName("api.tasks.index");

        routes.MapPost(
            "/tasks",
            static (CreateTaskRequest request, PlaygroundTaskStore store) =>
            {
                TaskItem task = store.Add(request.Title, request.Notes);
                return TypedResults.Created($"/api/tasks/{task.Id}", task);
            })
            .WithName("api.tasks.store");
    }
}
