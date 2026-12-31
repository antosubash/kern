using System.Globalization;
using System.Security.Claims;
using Kern.Auth;
using Kern.Notes.Data;
using Kern.Notes.Models;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Kern.Notes.Handlers.Auth;

public static class AuthHandler
{
    private const string _invalidCredentials = "Invalid email or password.";

    // Verifying against a throwaway hash when the email is unknown keeps response time independent of account existence.
    private static readonly string _timingEqualizerHash =
        new PasswordHasher<User>().HashPassword(new User(), "kern-notes-timing-equalizer");

    public static async Task<Results<Created<UserResponse>, ValidationProblem>> Register(
        RegisterRequest request,
        NotesDbContext db,
        IPasswordHasher<User> hasher,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(hasher);
        ArgumentNullException.ThrowIfNull(timeProvider);

        string email = request.Email.Trim().ToLowerInvariant();
        if (await db.Users.AnyAsync(user => user.Email == email, cancellationToken))
        {
            return DuplicateEmail();
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        User user = new()
        {
            Name = request.Name.Trim(),
            Email = email,
            CreatedAt = now,
            UpdatedAt = now,
        };
        user.Password = hasher.HashPassword(user, request.Password);
        db.Users.Add(user);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // A concurrent registration won the race; the unique index is the authority.
            return DuplicateEmail();
        }

        return TypedResults.Created((string?)null, ToResponse(user));
    }

    public static async Task<Results<Ok<UserResponse>, ProblemHttpResult>> Login(
        HttpContext httpContext,
        LoginRequest request,
        NotesDbContext db,
        IPasswordHasher<User> hasher,
        IKernSessionManager sessionManager,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(hasher);
        ArgumentNullException.ThrowIfNull(sessionManager);

        string email = request.Email.Trim().ToLowerInvariant();
        User? user = await db.Users.FirstOrDefaultAsync(candidate => candidate.Email == email, cancellationToken);
        if (user is null)
        {
            _ = hasher.VerifyHashedPassword(new User(), _timingEqualizerHash, request.Password);
            return InvalidCredentials();
        }

        PasswordVerificationResult verification = hasher.VerifyHashedPassword(user, user.Password, request.Password);
        if (verification == PasswordVerificationResult.Failed)
        {
            return InvalidCredentials();
        }

        if (verification == PasswordVerificationResult.SuccessRehashNeeded)
        {
            user.Password = hasher.HashPassword(user, request.Password);
            await db.SaveChangesAsync(cancellationToken);
        }

        Claim[] claims =
        [
            new(ClaimTypes.NameIdentifier, user.Id.ToString(CultureInfo.InvariantCulture)),
            new(ClaimTypes.Name, user.Name),
            new(ClaimTypes.Email, user.Email),
        ];
        ClaimsPrincipal principal = new(new ClaimsIdentity(claims, KernAuthDefaults.AuthenticationScheme));

        // SignInAsync always mints a fresh session id and cookie key, which is the session-fixation defence.
        _ = await sessionManager.SignInAsync(httpContext, principal, cancellationToken: cancellationToken);
        return TypedResults.Ok(ToResponse(user));
    }

    public static async Task<Results<Ok<UserResponse>, UnauthorizedHttpResult>> Me(
        ClaimsPrincipal principal,
        NotesDbContext db,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (CurrentUser.GetId(principal) is not long userId)
        {
            return TypedResults.Unauthorized();
        }

        // Cookie sessions already carry Name and Email claims; only API-token principals need a database lookup.
        string? nameClaim = principal.FindFirstValue(ClaimTypes.Name);
        string? emailClaim = principal.FindFirstValue(ClaimTypes.Email);
        if (!string.IsNullOrEmpty(nameClaim) && !string.IsNullOrEmpty(emailClaim))
        {
            return TypedResults.Ok(new UserResponse(userId, nameClaim, emailClaim));
        }

        UserResponse? user = await db.Users
            .AsNoTracking()
            .Where(candidate => candidate.Id == userId)
            .Select(candidate => new UserResponse(candidate.Id, candidate.Name, candidate.Email))
            .FirstOrDefaultAsync(cancellationToken);

        return user is null ? TypedResults.Unauthorized() : TypedResults.Ok(user);
    }

    public static async Task<NoContent> Logout(
        HttpContext httpContext,
        IKernSessionManager sessionManager,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sessionManager);

        await sessionManager.SignOutAsync(httpContext, cancellationToken);
        return TypedResults.NoContent();
    }

    private static UserResponse ToResponse(User user) => new(user.Id, user.Name, user.Email);

    private static ValidationProblem DuplicateEmail() =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["email"] = ["The email has already been taken."],
        });

    private static ProblemHttpResult InvalidCredentials() =>
        TypedResults.Problem(_invalidCredentials, statusCode: StatusCodes.Status401Unauthorized);
}
