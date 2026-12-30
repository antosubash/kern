using Kern.Playground.Handlers.Assistant;
using Kern.Playground.Handlers.Home;
using Kern.Playground.Handlers.Ssr;
using Kern.Playground.Handlers.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace Kern.Playground.Routes;

public static class WebRoutes
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        routes.MapGet("/", HomeHandler.Show).WithName("home");
        routes.MapGet("/tasks", TasksHandler.Index).WithName("tasks.index");
        routes.MapPost("/tasks", TasksHandler.Store).WithName("tasks.store");
        routes.MapGet("/assistant", AssistantHandler.Show).WithName("assistant.show");
        routes.MapGet("/ssr", SsrHandler.Show).WithName("ssr.home");
    }
}
