using Kern.Notes.Handlers.Home;

namespace Kern.Notes.Routes;

public static class WebRoutes
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        routes.MapGet("/", HomeHandler.Show).WithName("home");
    }
}
