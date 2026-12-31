using Kern.Playground.Handlers.Assistant;
using Kern.Playground.Handlers.Auth;
using Kern.Playground.Handlers.Home;
using Kern.Playground.Handlers.Notifications;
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
        AttachmentRoutes.MapWeb(routes);

        routes.MapGet("/notifications", NotificationsSsrHandler.Index).RequireAuthorization().WithName("notifications.index");
        routes.MapPost("/notifications/{id:guid}/read", NotificationsSsrHandler.MarkRead).RequireAuthorization().WithName("notifications.read");
        routes.MapPost("/notifications/read-all", NotificationsSsrHandler.MarkAllRead).RequireAuthorization().WithName("notifications.readAll");
        routes.MapPost("/notifications/preferences", NotificationsSsrHandler.UpdatePreference).RequireAuthorization().WithName("notifications.preferences");

        routes.MapGet("/login", AuthHandler.ShowLogin).WithName("auth.login");
        routes.MapPost("/login", AuthHandler.Login).RequireRateLimiting("auth-login").WithName("auth.login.store");
        routes.MapPost("/logout", AuthHandler.Logout).WithName("auth.logout");
        routes.MapGet("/account", AuthHandler.ShowAccount).RequireAuthorization().WithName("auth.account");
    }
}
