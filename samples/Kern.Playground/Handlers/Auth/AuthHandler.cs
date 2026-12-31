using System.Globalization;
using System.Security.Claims;
using Kern.Auth;
using Kern.Inertia;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Kern.Realtime;
using Microsoft.AspNetCore.Http;

namespace Kern.Playground.Handlers.Auth;

public static class AuthHandler
{
    private const string _invalidCredentialsMessage = "Invalid email or password.";

    public static IResult ShowLogin(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        bool expired = string.Equals(httpContext.Request.Query["expired"], "1", StringComparison.Ordinal);
        string? rawReturnUrl = httpContext.Request.Query["returnUrl"].FirstOrDefault();
        string? returnUrl = KernRedirectValidator.IsSafeLocalUrl(rawReturnUrl) ? rawReturnUrl : null;

        return Kern.Inertia.Inertia.Render(
            "Login",
            new InertiaProps
            {
                ["appName"] = "Kern Playground",
                ["expired"] = expired,
                ["returnUrl"] = returnUrl,
                ["demoEmail"] = PlaygroundUserStore.DemoEmail,
            });
    }

    public static async Task<IResult> Login(
        HttpContext httpContext,
        LoginRequest request,
        IPlaygroundUserStore userStore,
        IKernSessionManager sessionManager,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(userStore);
        ArgumentNullException.ThrowIfNull(sessionManager);

        PlaygroundUserRecord? user = await userStore.ValidateCredentialsAsync(
            request.Email,
            request.Password,
            cancellationToken);

        if (user is null)
        {
            return Results.Json(
                new
                {
                    message = _invalidCredentialsMessage,
                    errors = new Dictionary<string, string[]>(StringComparer.Ordinal)
                    {
                        ["email"] = [_invalidCredentialsMessage],
                    },
                },
                statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        Kern.Core.Permissions.IKernPermissionManager? permissionManager =
            httpContext.RequestServices.GetService<Kern.Core.Permissions.IKernPermissionManager>();
        if (permissionManager is not null)
        {
            await permissionManager.SyncDeclaredRolesAsync(cancellationToken);
            Kern.Core.Permissions.KernRole assignedRole = string.Equals(user.Id, "admin-user", StringComparison.Ordinal)
                ? Kern.Playground.Authorization.AppRoles.Admin
                : Kern.Playground.Authorization.AppRoles.Member;
            _ = await permissionManager.AssignRoleAsync(user.Id, assignedRole, cancellationToken);
        }

        ClaimsPrincipal principal = CreatePrincipal(user);
        _ = await sessionManager.SignInAsync(httpContext, principal, cancellationToken: cancellationToken);

        string destination = KernRedirectValidator.SanitizeReturnUrl(request.ReturnUrl, "/account");
        return Results.Redirect(destination);
    }

    public static async Task<IResult> Logout(
        HttpContext httpContext,
        IKernSessionManager sessionManager,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(sessionManager);

        await sessionManager.SignOutAsync(httpContext, cancellationToken);
        return Results.Redirect("/login");
    }

    public static async Task<IResult> ShowAccount(
        HttpContext httpContext,
        IKernSessionManager sessionManager,
        KernRealtimeOptions realtimeOptions,
        IKernTwoFactorManager twoFactorManager,
        IKernPasskeyManager passkeyManager,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(sessionManager);
        ArgumentNullException.ThrowIfNull(realtimeOptions);
        ArgumentNullException.ThrowIfNull(twoFactorManager);
        ArgumentNullException.ThrowIfNull(passkeyManager);
        ArgumentNullException.ThrowIfNull(timeProvider);

        AuthUserSummary? currentUser = GetCurrentUser(httpContext.User);
        if (currentUser is null)
        {
            return Results.Unauthorized();
        }

        string currentSessionId = httpContext.User.FindFirstValue(KernAuthDefaults.SessionIdClaimType) ?? string.Empty;
        IReadOnlyList<AuthSessionSummary> activeSessions = await sessionManager.ListActiveSessionsAsync(
            currentUser.Id,
            limit: 50,
            cancellationToken);

        List<AccountSessionItem> sessions = MapSessions(activeSessions, currentSessionId);
        AccountSecuritySummary security = await Routes.AuthSecurityRoutes.BuildSummaryAsync(
            httpContext,
            currentUser.Id,
            twoFactorManager,
            passkeyManager,
            timeProvider,
            cancellationToken);

        return Kern.Inertia.Inertia.Render(
            "Account",
            new InertiaProps
            {
                ["appName"] = "Kern Playground",
                ["user"] = currentUser,
                ["currentSessionId"] = currentSessionId,
                ["privateChannel"] = $"users:{currentUser.Id}",
                ["realtimeHubPath"] = realtimeOptions.HubPath,
                ["sessions"] = sessions,
                ["security"] = security,
            });
    }

    internal static ClaimsPrincipal CreatePrincipal(PlaygroundUserRecord user)
    {
        string role = string.Equals(user.Id, "admin-user", StringComparison.Ordinal) ? "Admin" : "Member";
        Claim[] claims =
        [
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Email, user.Email),
            new(ClaimTypes.Name, user.Name),
            new(ClaimTypes.Role, role),
        ];

        ClaimsIdentity identity = new(claims, KernAuthDefaults.AuthenticationScheme);
        return new ClaimsPrincipal(identity);
    }

    internal static AuthUserSummary? GetCurrentUser(ClaimsPrincipal principal)
    {
        if (principal.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        string? userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return null;
        }

        return new AuthUserSummary(
            userId,
            principal.FindFirstValue(ClaimTypes.Email) ?? string.Empty,
            principal.FindFirstValue(ClaimTypes.Name) ?? string.Empty);
    }

    internal static List<AccountSessionItem> MapSessions(
        IReadOnlyList<AuthSessionSummary> sessions,
        string currentSessionId)
    {
        List<AccountSessionItem> items = new(sessions.Count);
        foreach (AuthSessionSummary session in sessions)
        {
            string sessionId = session.SessionId.ToString("D", CultureInfo.InvariantCulture);
            items.Add(new AccountSessionItem(
                sessionId,
                session.CreatedAt,
                session.LastSeenAt,
                session.ExpiresAt,
                string.Equals(sessionId, currentSessionId, StringComparison.Ordinal)));
        }

        return items;
    }
}
