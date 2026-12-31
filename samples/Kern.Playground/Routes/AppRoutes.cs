using Kern.Core.Routing;

namespace Kern.Playground.Routes;

/// <summary>
/// Single-file compile-time route manifest generating strongly-typed C# URL builders
/// and strict TypeScript route helpers (<c>Resources/js/generated/routes.ts</c>).
/// Verified against <c>EndpointDataSource</c> at startup via <c>options.Routes.DeclareRoutes(AppRoutes.All)</c>.
/// </summary>
[KernRoutes]
[KernRoute("home", "/", "GET")]
[KernRoute("tasks.index", "/tasks", "GET")]
[KernRoute("tasks.store", "/tasks", "POST")]
[KernRoute("api.tasks.index", "/api/tasks", "GET")]
[KernRoute("api.tasks.store", "/api/tasks", "POST")]
[KernRoute("api.tasks.patch", "/api/tasks/{id:int}", "PATCH")]
[KernRoute("api.tasks.delete", "/api/tasks/{id:int}", "DELETE")]
[KernRoute("api.tasks.search", "/api/tasks/search", "GET")]
[KernRoute("api.tasks.stats", "/api/tasks/stats", "GET")]
public static partial class AppRoutes
{
}
