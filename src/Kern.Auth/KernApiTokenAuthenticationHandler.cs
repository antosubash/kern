using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Kern.Auth;

public sealed class KernApiTokenAuthenticationOptions : AuthenticationSchemeOptions
{
}

public sealed class KernApiTokenAuthenticationHandler : AuthenticationHandler<KernApiTokenAuthenticationOptions>
{
    private const string _bearerPrefix = "Bearer ";
    private const string _failureErrorKey = "Kern.Auth.ApiTokenError";

    private readonly IKernApiTokenManager _tokenManager;

    public KernApiTokenAuthenticationHandler(
        IOptionsMonitor<KernApiTokenAuthenticationOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IKernApiTokenManager tokenManager)
        : base(options, logger, encoder)
    {
        ArgumentNullException.ThrowIfNull(tokenManager);
        _tokenManager = tokenManager;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("Authorization", out StringValues headerValues) || headerValues.Count == 0)
        {
            return AuthenticateResult.NoResult();
        }

        if (headerValues.Count != 1)
        {
            return FailMalformed();
        }

        string? rawHeader = headerValues[0];
        if (string.IsNullOrWhiteSpace(rawHeader)
            || !rawHeader.StartsWith(_bearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return FailMalformed();
        }

        string tokenValue = rawHeader[_bearerPrefix.Length..];
        if (string.IsNullOrEmpty(tokenValue)
            || tokenValue.Any(static ch => char.IsWhiteSpace(ch) || char.IsControl(ch)))
        {
            return FailMalformed();
        }

        ApiTokenSummary? token = await _tokenManager.AuthenticateAsync(tokenValue, Context.RequestAborted);
        if (token is null)
        {
            Context.Items[_failureErrorKey] = "invalid_token";
            // Never echo token contents in failure reasons or logs (Rule 14).
            return AuthenticateResult.Fail("Invalid or expired API token.");
        }

        List<Claim> claims =
        [
            new(ClaimTypes.NameIdentifier, token.UserId),
            new(ClaimTypes.Name, token.UserId),
            new(KernAuthDefaults.ApiTokenIdClaimType, token.TokenId.ToString("D", CultureInfo.InvariantCulture)),
        ];

        foreach (string scope in token.Scopes)
        {
            claims.Add(new Claim(KernAuthDefaults.ApiTokenScopeClaimType, scope));
        }

        ClaimsIdentity identity = new(claims, Scheme.Name);
        ClaimsPrincipal principal = new(identity);
        AuthenticationTicket ticket = new(principal, Scheme.Name);
        return AuthenticateResult.Success(ticket);
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        string? error = Context.Items.TryGetValue(_failureErrorKey, out object? value) ? value as string : null;
        Response.Headers.WWWAuthenticate = error is not null
            ? $"Bearer error=\"{error}\""
            : "Bearer";

        return Task.CompletedTask;
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        Response.Headers.WWWAuthenticate = "Bearer error=\"insufficient_scope\"";
        return Task.CompletedTask;
    }

    private AuthenticateResult FailMalformed()
    {
        Context.Items[_failureErrorKey] = "invalid_request";
        // Never echo header contents in failure reasons or logs (Rule 14).
        return AuthenticateResult.Fail("Malformed Authorization header.");
    }
}
