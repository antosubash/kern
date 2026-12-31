using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;

namespace Kern.Auth;

public interface IKernSessionManager
{
    Task<Guid> SignInAsync(
        HttpContext httpContext,
        ClaimsPrincipal principal,
        AuthenticationProperties? properties = null,
        CancellationToken cancellationToken = default);

    Task SignOutAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken = default);

    Task<bool> RevokeSessionAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default);

    Task<int> RevokeAllForUserAsync(
        string userId,
        CancellationToken cancellationToken = default);

    Task<int> RevokeOtherForUserAsync(
        string userId,
        Guid exceptSessionId,
        CancellationToken cancellationToken = default);

    Task<Guid> ElevateSessionAsync(
        HttpContext httpContext,
        string authenticationMethod,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AuthSessionSummary>> ListActiveSessionsAsync(
        string? userId = null,
        int limit = 50,
        CancellationToken cancellationToken = default);
}
