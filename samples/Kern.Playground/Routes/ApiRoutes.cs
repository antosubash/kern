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
            static async (ITaskRepository repository, CancellationToken cancellationToken) =>
                TypedResults.Ok(await repository.GetAllAsync(cancellationToken)))
            .WithName("api.tasks.index");

        routes.MapPost(
            "/tasks",
            static async (CreateTaskRequest request, ITaskRepository repository, CancellationToken cancellationToken) =>
            {
                TaskItem task = await repository.AddAsync(request.Title, request.Notes, cancellationToken);
                return TypedResults.Created($"/api/tasks/{task.Id}", task);
            })
            .WithName("api.tasks.store");
    }
}
