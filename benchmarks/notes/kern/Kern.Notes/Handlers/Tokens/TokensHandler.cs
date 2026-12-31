using System.Globalization;
using System.Security.Claims;
using Kern.Auth;
using Kern.Notes.Models;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Kern.Notes.Handlers.Tokens;

public static class TokensHandler
{
    public static async Task<Results<Created<TokenResponse>, UnauthorizedHttpResult>> Store(
        CreateTokenRequest request,
        ClaimsPrincipal principal,
        IKernApiTokenManager tokenManager,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(tokenManager);

        if (CurrentUser.GetId(principal) is not long userId)
        {
            return TypedResults.Unauthorized();
        }

        IssuedApiToken issued = await tokenManager.CreateTokenAsync(
            userId.ToString(CultureInfo.InvariantCulture),
            request.Name.Trim(),
            cancellationToken: cancellationToken);

        return TypedResults.Created((string?)null, new TokenResponse(issued.PlaintextToken));
    }
}
