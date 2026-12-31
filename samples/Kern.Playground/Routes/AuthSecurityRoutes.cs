using System.Buffers.Text;
using System.Globalization;
using System.Security.Claims;
using Kern.Auth;
using Kern.Playground.Handlers.Auth;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kern.Playground.Routes;

public static class AuthSecurityRoutes
{
    private const string _invalidCredentialsMessage = "Invalid password.";
    private const string _invalidPasskeyIdMessage = "Invalid passkey identifier.";

    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        routes.MapGet("/auth/security", GetSecuritySummaryAsync)
            .RequireAuthorization()
            .WithName("api.auth.security.show");

        routes.MapPost("/auth/step-up", StepUpWithPasswordAsync)
            .RequireAuthorization()
            .RequireRateLimiting("auth-login")
            .WithName("api.auth.stepUp");

        routes.MapPost("/auth/step-up/check", CheckStepUpAsync)
            .RequireAuthorization()
            .RequireRecentAuthentication()
            .WithName("api.auth.stepUp.check");

        routes.MapPost("/auth/totp/enroll", BeginTotpEnrollmentAsync)
            .RequireAuthorization()
            .RequireRecentAuthentication()
            .RequireRateLimiting("auth-totp")
            .WithName("api.auth.totp.enroll");

        routes.MapPost("/auth/totp/confirm", ConfirmTotpEnrollmentAsync)
            .RequireAuthorization()
            .RequireRateLimiting("auth-totp")
            .WithName("api.auth.totp.confirm");

        routes.MapPost("/auth/totp/verify", VerifyTotpAsync)
            .RequireAuthorization()
            .RequireRateLimiting("auth-totp")
            .WithName("api.auth.totp.verify");

        routes.MapPost("/auth/totp/recovery", VerifyRecoveryCodeAsync)
            .RequireAuthorization()
            .RequireRateLimiting("auth-recovery")
            .WithName("api.auth.totp.recovery");

        routes.MapPost("/auth/totp/recovery/regenerate", RegenerateRecoveryCodesAsync)
            .RequireAuthorization()
            .RequireRecentAuthentication()
            .RequireRateLimiting("auth-recovery")
            .WithName("api.auth.totp.recovery.regenerate");

        routes.MapDelete("/auth/totp", DisableTotpAsync)
            .RequireAuthorization()
            .RequireRecentAuthentication()
            .RequireRateLimiting("auth-totp")
            .WithName("api.auth.totp.destroy");

        routes.MapPost("/auth/passkeys/register/options", BeginPasskeyRegistrationAsync)
            .RequireAuthorization()
            .RequireRecentAuthentication()
            .RequireRateLimiting("auth-passkey-manage")
            .WithName("api.auth.passkeys.register.options");

        routes.MapPost("/auth/passkeys/register", CompletePasskeyRegistrationAsync)
            .RequireAuthorization()
            .RequireRecentAuthentication()
            .RequireRateLimiting("auth-passkey-manage")
            .WithName("api.auth.passkeys.register");

        routes.MapPost("/auth/passkeys/assert/options", BeginPasskeyAssertionAsync)
            .RequireRateLimiting("auth-passkey")
            .WithName("api.auth.passkeys.assert.options");

        routes.MapPost("/auth/passkeys/assert", CompletePasskeyAssertionAsync)
            .RequireRateLimiting("auth-passkey")
            .WithName("api.auth.passkeys.assert");

        routes.MapDelete("/auth/passkeys/{credentialId}", RemovePasskeyAsync)
            .RequireAuthorization()
            .RequireRecentAuthentication()
            .RequireRateLimiting("auth-passkey-manage")
            .WithName("api.auth.passkeys.destroy");
    }

    internal static async Task<AccountSecuritySummary> BuildSummaryAsync(
        HttpContext httpContext,
        string userId,
        IKernTwoFactorManager twoFactor,
        IKernPasskeyManager passkeys,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        TwoFactorStatus status = await twoFactor.GetStatusAsync(userId, cancellationToken);
        IReadOnlyList<PasskeySummary> list = await passkeys.ListAsync(userId, cancellationToken);
        bool stepUpFresh = httpContext.User.HasRecentAuthentication(timeProvider, KernAuthDefaults.DefaultStepUpMaxAge);

        AccountPasskeyItem[] mapped = [.. list.Select(static p => new AccountPasskeyItem(
            p.CredentialIdEncoded,
            p.Name,
            p.SignCount,
            p.CreatedAt,
            p.LastUsedAt))];

        return new AccountSecuritySummary(
            status.TotpEnabled,
            status.RemainingRecoveryCodes,
            status.ConfirmedAt,
            stepUpFresh,
            mapped);
    }

    private static async Task<IResult> GetSecuritySummaryAsync(
        HttpContext httpContext,
        IKernTwoFactorManager twoFactor,
        IKernPasskeyManager passkeys,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        AuthUserSummary? currentUser = AuthHandler.GetCurrentUser(httpContext.User);
        if (currentUser is null)
        {
            return Results.Unauthorized();
        }

        AccountSecuritySummary summary = await BuildSummaryAsync(
            httpContext,
            currentUser.Id,
            twoFactor,
            passkeys,
            timeProvider,
            cancellationToken);

        return Results.Ok(new
        {
            summary.TotpEnabled,
            summary.RemainingRecoveryCodes,
            summary.TotpConfirmedAt,
            summary.StepUpFresh,
            authTime = httpContext.User.GetAuthenticationTime(),
            passkeys = summary.Passkeys,
        });
    }

    private static async Task<IResult> StepUpWithPasswordAsync(
        HttpContext httpContext,
        StepUpPasswordRequest request,
        IPlaygroundUserStore userStore,
        IKernSessionManager sessionManager,
        CancellationToken cancellationToken)
    {
        AuthUserSummary? currentUser = AuthHandler.GetCurrentUser(httpContext.User);
        if (currentUser is null)
        {
            return Results.Unauthorized();
        }

        PlaygroundUserRecord? user = await userStore.ValidateCredentialsAsync(
            currentUser.Email,
            request.Password,
            cancellationToken);

        if (user is null)
        {
            return Results.Json(
                new { error = _invalidCredentialsMessage },
                statusCode: StatusCodes.Status401Unauthorized);
        }

        Guid sessionId = await sessionManager.ElevateSessionAsync(httpContext, "pwd", cancellationToken);
        return Results.Ok(new
        {
            elevated = true,
            sessionId = sessionId.ToString("D", CultureInfo.InvariantCulture),
        });
    }

    private static IResult CheckStepUpAsync(HttpContext httpContext) =>
        Results.Ok(new
        {
            ok = true,
            authTime = httpContext.User.GetAuthenticationTime(),
        });

    private static async Task<IResult> BeginTotpEnrollmentAsync(
        HttpContext httpContext,
        IKernTwoFactorManager twoFactor,
        CancellationToken cancellationToken)
    {
        AuthUserSummary? currentUser = AuthHandler.GetCurrentUser(httpContext.User);
        if (currentUser is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            TotpEnrollmentStart enrollment = await twoFactor.BeginTotpEnrollmentAsync(
                currentUser.Id,
                currentUser.Email,
                cancellationToken);

            return Results.Ok(new
            {
                sharedSecretBase32 = enrollment.SharedSecretBase32,
                provisioningUri = enrollment.ProvisioningUri.AbsoluteUri,
            });
        }
        catch (InvalidOperationException ex)
        {
            return Results.Conflict(new { error = ex.Message });
        }
    }

    private static async Task<IResult> ConfirmTotpEnrollmentAsync(
        HttpContext httpContext,
        TotpCodeRequest request,
        IKernTwoFactorManager twoFactor,
        CancellationToken cancellationToken)
    {
        AuthUserSummary? currentUser = AuthHandler.GetCurrentUser(httpContext.User);
        if (currentUser is null)
        {
            return Results.Unauthorized();
        }

        Guid? currentSessionId = GetCurrentSessionId(httpContext.User);
        TotpConfirmResult result = await twoFactor.ConfirmTotpEnrollmentAsync(
            currentUser.Id,
            request.Code,
            currentSessionId,
            cancellationToken);

        if (!result.Succeeded)
        {
            return Results.Json(new { error = result.Error }, statusCode: StatusCodes.Status400BadRequest);
        }

        return Results.Ok(new
        {
            enabled = true,
            recoveryCodes = result.RecoveryCodes,
        });
    }

    private static async Task<IResult> VerifyTotpAsync(
        HttpContext httpContext,
        TotpCodeRequest request,
        IKernTwoFactorManager twoFactor,
        IKernSessionManager sessionManager,
        CancellationToken cancellationToken)
    {
        AuthUserSummary? currentUser = AuthHandler.GetCurrentUser(httpContext.User);
        if (currentUser is null)
        {
            return Results.Unauthorized();
        }

        TwoFactorVerifyOutcome outcome = await twoFactor.VerifyTotpAsync(
            currentUser.Id,
            request.Code,
            cancellationToken);

        if (!outcome.Succeeded)
        {
            return Results.Json(new { error = outcome.Error }, statusCode: StatusCodes.Status400BadRequest);
        }

        Guid sessionId = await sessionManager.ElevateSessionAsync(httpContext, "totp", cancellationToken);
        return Results.Ok(new
        {
            verified = true,
            method = outcome.Method,
            sessionId = sessionId.ToString("D", CultureInfo.InvariantCulture),
        });
    }

    private static async Task<IResult> VerifyRecoveryCodeAsync(
        HttpContext httpContext,
        RecoveryCodeRequest request,
        IKernTwoFactorManager twoFactor,
        IKernSessionManager sessionManager,
        CancellationToken cancellationToken)
    {
        AuthUserSummary? currentUser = AuthHandler.GetCurrentUser(httpContext.User);
        if (currentUser is null)
        {
            return Results.Unauthorized();
        }

        TwoFactorVerifyOutcome outcome = await twoFactor.VerifyRecoveryCodeAsync(
            currentUser.Id,
            request.Code,
            cancellationToken);

        if (!outcome.Succeeded)
        {
            return Results.Json(new { error = outcome.Error }, statusCode: StatusCodes.Status400BadRequest);
        }

        Guid sessionId = await sessionManager.ElevateSessionAsync(httpContext, "recovery", cancellationToken);
        return Results.Ok(new
        {
            verified = true,
            method = outcome.Method,
            sessionId = sessionId.ToString("D", CultureInfo.InvariantCulture),
        });
    }

    private static async Task<IResult> RegenerateRecoveryCodesAsync(
        HttpContext httpContext,
        IKernTwoFactorManager twoFactor,
        CancellationToken cancellationToken)
    {
        AuthUserSummary? currentUser = AuthHandler.GetCurrentUser(httpContext.User);
        if (currentUser is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            IReadOnlyList<string> codes = await twoFactor.RegenerateRecoveryCodesAsync(currentUser.Id, cancellationToken);
            return Results.Ok(new { recoveryCodes = codes });
        }
        catch (InvalidOperationException ex)
        {
            return Results.Conflict(new { error = ex.Message });
        }
    }

    private static async Task<IResult> DisableTotpAsync(
        HttpContext httpContext,
        IKernTwoFactorManager twoFactor,
        CancellationToken cancellationToken)
    {
        AuthUserSummary? currentUser = AuthHandler.GetCurrentUser(httpContext.User);
        if (currentUser is null)
        {
            return Results.Unauthorized();
        }

        Guid? currentSessionId = GetCurrentSessionId(httpContext.User);
        bool disabled = await twoFactor.DisableTotpAsync(currentUser.Id, currentSessionId, cancellationToken);
        return disabled
            ? Results.Ok(new { disabled = true })
            : Results.NotFound(new { error = "Two-factor authentication is not enabled." });
    }

    private static async Task<IResult> BeginPasskeyRegistrationAsync(
        HttpContext httpContext,
        IKernPasskeyManager passkeys,
        CancellationToken cancellationToken)
    {
        AuthUserSummary? currentUser = AuthHandler.GetCurrentUser(httpContext.User);
        if (currentUser is null)
        {
            return Results.Unauthorized();
        }

        PasskeyOptionsResult options = await passkeys.BeginRegistrationAsync(
            httpContext,
            currentUser.Id,
            currentUser.Email,
            currentUser.Name,
            cancellationToken);

        return Results.Ok(new
        {
            challengeHandle = options.ChallengeHandle,
            optionsJson = options.OptionsJson,
            expiresAt = options.ExpiresAt,
        });
    }

    private static async Task<IResult> CompletePasskeyRegistrationAsync(
        HttpContext httpContext,
        PasskeyRegisterCompleteRequest request,
        IKernPasskeyManager passkeys,
        CancellationToken cancellationToken)
    {
        AuthUserSummary? currentUser = AuthHandler.GetCurrentUser(httpContext.User);
        if (currentUser is null)
        {
            return Results.Unauthorized();
        }

        Guid? currentSessionId = GetCurrentSessionId(httpContext.User);
        PasskeyRegistrationOutcome outcome = await passkeys.CompleteRegistrationAsync(
            httpContext,
            currentUser.Id,
            request.ChallengeHandle,
            request.CredentialJson,
            request.Name,
            currentSessionId,
            cancellationToken);

        if (!outcome.Succeeded || outcome.Passkey is null)
        {
            return Results.Json(new { error = outcome.Error }, statusCode: StatusCodes.Status400BadRequest);
        }

        return Results.Created(
            $"/api/auth/passkeys/{outcome.Passkey.CredentialIdEncoded}",
            new
            {
                passkey = new AccountPasskeyItem(
                    outcome.Passkey.CredentialIdEncoded,
                    outcome.Passkey.Name,
                    outcome.Passkey.SignCount,
                    outcome.Passkey.CreatedAt,
                    outcome.Passkey.LastUsedAt),
            });
    }

    private static async Task<IResult> BeginPasskeyAssertionAsync(
        HttpContext httpContext,
        PasskeyAssertOptionsRequest request,
        IPlaygroundUserStore userStore,
        IKernPasskeyManager passkeys,
        CancellationToken cancellationToken)
    {
        string? userId = null;
        if (!string.IsNullOrWhiteSpace(request.Email))
        {
            PlaygroundUserRecord? user = await userStore.FindByEmailAsync(request.Email, cancellationToken);
            userId = user?.Id;
        }

        PasskeyOptionsResult options = await passkeys.BeginAssertionAsync(
            httpContext,
            userId,
            cancellationToken);

        return Results.Ok(new
        {
            challengeHandle = options.ChallengeHandle,
            optionsJson = options.OptionsJson,
            expiresAt = options.ExpiresAt,
        });
    }

    private static async Task<IResult> CompletePasskeyAssertionAsync(
        HttpContext httpContext,
        PasskeyAssertCompleteRequest request,
        IPlaygroundUserStore userStore,
        IKernPasskeyManager passkeys,
        IKernSessionManager sessionManager,
        CancellationToken cancellationToken)
    {
        PasskeyAssertionOutcome outcome = await passkeys.CompleteAssertionAsync(
            httpContext,
            request.ChallengeHandle,
            request.CredentialJson,
            expectedUserId: null,
            cancellationToken);

        if (!outcome.Succeeded || outcome.UserId is null)
        {
            return Results.Json(new { error = outcome.Error }, statusCode: StatusCodes.Status401Unauthorized);
        }

        PlaygroundUserRecord? user = await userStore.FindByIdAsync(outcome.UserId, cancellationToken);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        ClaimsPrincipal principal = AuthHandler.CreatePrincipal(user);
        if (principal.Identity is ClaimsIdentity identity)
        {
            identity.AddClaim(new Claim(KernAuthDefaults.AuthenticationMethodsClaimType, "passkey"));
        }

        Guid sessionId = await sessionManager.SignInAsync(
            httpContext,
            principal,
            cancellationToken: cancellationToken);

        return Results.Ok(new
        {
            user = new AuthUserSummary(user.Id, user.Email, user.Name),
            sessionId = sessionId.ToString("D", CultureInfo.InvariantCulture),
        });
    }

    private static async Task<IResult> RemovePasskeyAsync(
        string credentialId,
        HttpContext httpContext,
        IKernPasskeyManager passkeys,
        CancellationToken cancellationToken)
    {
        AuthUserSummary? currentUser = AuthHandler.GetCurrentUser(httpContext.User);
        if (currentUser is null)
        {
            return Results.Unauthorized();
        }

        byte[] rawId;
        try
        {
            rawId = Base64Url.DecodeFromChars(credentialId);
        }
        catch (FormatException)
        {
            return Results.Json(new { error = _invalidPasskeyIdMessage }, statusCode: StatusCodes.Status400BadRequest);
        }

        if (rawId.Length is 0 or > 1024)
        {
            return Results.Json(new { error = _invalidPasskeyIdMessage }, statusCode: StatusCodes.Status400BadRequest);
        }

        Guid? currentSessionId = GetCurrentSessionId(httpContext.User);
        bool removed = await passkeys.RemoveAsync(currentUser.Id, rawId, currentSessionId, cancellationToken);
        return removed
            ? Results.Ok(new { removed = true })
            : Results.NotFound();
    }

    private static Guid? GetCurrentSessionId(ClaimsPrincipal principal)
    {
        string? raw = principal.FindFirstValue(KernAuthDefaults.SessionIdClaimType);
        return Guid.TryParse(raw, CultureInfo.InvariantCulture, out Guid sessionId) && sessionId != Guid.Empty
            ? sessionId
            : null;
    }
}
