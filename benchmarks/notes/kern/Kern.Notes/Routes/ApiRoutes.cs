using Kern.Notes.Handlers.Auth;
using Kern.Notes.Handlers.Notes;
using Kern.Notes.Handlers.PublicNotes;
using Kern.Notes.Handlers.Tokens;
using Kern.Notes.Models;

namespace Kern.Notes.Routes;

// Mapped under KernRouteOptions.ApiPrefix ("/api"); Kern.Auth answers unauthenticated /api requests with 401, never a redirect.
public static class ApiRoutes
{
    public const string SessionOnlyPolicy = "session-only";

    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        routes.MapGet("/health", static () => TypedResults.Ok(new HealthResponse("ok"))).WithName("api.health");

        routes.MapGet("/public/notes", PublicNotesHandler.Index).WithName("api.public.notes.index");
        routes.MapGet("/public/notes/{id:long}", PublicNotesHandler.Show).WithName("api.public.notes.show");

        routes.MapPost("/register", AuthHandler.Register).WithName("api.register");
        routes.MapPost("/login", AuthHandler.Login).WithName("api.login");

        // Session cookie OR bearer token (Kern.Smart picks the scheme from the Authorization header).
        RouteGroupBuilder authenticated = routes.MapGroup(string.Empty).RequireAuthorization();
        authenticated.MapGet("/me", AuthHandler.Me).WithName("api.me");
        authenticated.MapGet("/notes", NotesHandler.Index).WithName("api.notes.index");
        authenticated.MapPost("/notes", NotesHandler.Store).WithName("api.notes.store");
        authenticated.MapGet("/notes/{id:long}", NotesHandler.Show).WithName("api.notes.show");
        authenticated.MapPatch("/notes/{id:long}", NotesHandler.Update).WithName("api.notes.update");
        authenticated.MapDelete("/notes/{id:long}", NotesHandler.Destroy).WithName("api.notes.destroy");

        // Session cookie only: authenticating strictly with Kern.Cookie ignores any bearer token.
        RouteGroupBuilder sessionOnly = routes.MapGroup(string.Empty).RequireAuthorization(SessionOnlyPolicy);
        sessionOnly.MapPost("/logout", AuthHandler.Logout).WithName("api.logout");
        sessionOnly.MapPost("/tokens", TokensHandler.Store).WithName("api.tokens.store");
    }
}
