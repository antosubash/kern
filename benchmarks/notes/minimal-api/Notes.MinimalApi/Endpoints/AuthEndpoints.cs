using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Notes.MinimalApi.Auth;
using Notes.MinimalApi.Contracts;
using Notes.MinimalApi.Data;
using Npgsql;

namespace Notes.MinimalApi.Endpoints;

public static class AuthEndpoints
{
    public const string SessionOnlyPolicy = "session";

    public static void MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");
        api.MapPost("/register", RegisterAsync);
        api.MapPost("/login", LoginAsync);
        api.MapGet("/me", Me).RequireAuthorization();
        api.MapPost("/logout", (Delegate)LogoutAsync).RequireAuthorization(SessionOnlyPolicy);
        api.MapPost("/tokens", CreateTokenAsync).RequireAuthorization(SessionOnlyPolicy);
    }

    private static async Task<Results<Created<UserResponse>, ValidationProblem>> RegisterAsync(
        RegisterRequest request, NotesDbContext db, IPasswordHasher<User> hasher, TimeProvider clock, CancellationToken ct)
    {
        var email = request.Email!.Trim().ToLowerInvariant();
        if (await db.Users.AnyAsync(u => u.Email == email, ct))
        {
            return DuplicateEmail();
        }

        var now = Clock.Now(clock);
        var user = new User { Name = request.Name!.Trim(), Email = email, Password = "", CreatedAt = now, UpdatedAt = now };
        user.Password = hasher.HashPassword(user, request.Password!);
        db.Users.Add(user);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return DuplicateEmail();
        }

        return TypedResults.Created($"/api/me", new UserResponse(user.Id, user.Name, user.Email));
    }

    private static ValidationProblem DuplicateEmail() => TypedResults.ValidationProblem(
        new Dictionary<string, string[]> { ["email"] = ["The email has already been taken."] });

    private static async Task<Results<Ok<UserResponse>, ProblemHttpResult>> LoginAsync(
        LoginRequest request, HttpContext http, NotesDbContext db, IPasswordHasher<User> hasher, CancellationToken ct)
    {
        var email = request.Email!.Trim().ToLowerInvariant();
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Email == email, ct);

        // Verify against a dummy hash for unknown emails so response timing does not reveal which emails exist.
        var hash = user?.Password ?? DummyHash.Value;
        var result = hasher.VerifyHashedPassword(user ?? DummyHash.User, hash, request.Password!);
        if (user is null || result == PasswordVerificationResult.Failed)
        {
            return TypedResults.Problem(title: "These credentials do not match our records.", statusCode: StatusCodes.Status401Unauthorized);
        }

        // The cookie handler renews the *current* session key on sign-in; sign out first so login always mints a
        // fresh server-side session (session-fixation protection).
        if ((await http.AuthenticateAsync(SessionScheme)).Succeeded)
        {
            await http.SignOutAsync(SessionScheme);
        }

        var principal = new ClaimsPrincipal(UserClaims.Identity(user.Id, user.Name, user.Email, SessionScheme));
        await http.SignInAsync(SessionScheme, principal);
        return TypedResults.Ok(new UserResponse(user.Id, user.Name, user.Email));
    }

    private static Ok<UserResponse> Me(ClaimsPrincipal user) => TypedResults.Ok(new UserResponse(
        user.Id(), user.FindFirstValue(ClaimTypes.Name)!, user.FindFirstValue(ClaimTypes.Email)!));

    private static async Task<NoContent> LogoutAsync(HttpContext http)
    {
        await http.SignOutAsync(SessionScheme);
        return TypedResults.NoContent();
    }

    private static async Task<Created<TokenResponse>> CreateTokenAsync(
        CreateTokenRequest request, ClaimsPrincipal user, NotesDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var token = PostgresTicketStore.Base64UrlKey();
        db.PersonalAccessTokens.Add(new PersonalAccessToken
        {
            UserId = user.Id(),
            Name = request.Name!.Trim(),
            TokenHash = PostgresTicketStore.Hash(token),
            CreatedAt = Clock.Now(clock),
        });
        await db.SaveChangesAsync(ct);
        return TypedResults.Created((string?)null, new TokenResponse(token));
    }

    private const string SessionScheme = Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme;

    private static class DummyHash
    {
        public static readonly User User = new() { Name = "", Email = "", Password = "" };
        public static readonly string Value = new PasswordHasher<User>().HashPassword(User, "dummy-password-for-timing");
    }
}

public static class Clock
{
    /// <summary>Microsecond precision so values returned at write time equal what PostgreSQL returns later.</summary>
    public static DateTime Now(TimeProvider clock)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        return now.AddTicks(-(now.Ticks % 10));
    }
}
