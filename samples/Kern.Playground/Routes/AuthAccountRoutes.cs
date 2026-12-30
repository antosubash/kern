using Kern.Auth;
using Kern.Mail;
using Kern.Playground.Components.Mail;
using Kern.Playground.Handlers.Auth;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kern.Playground.Routes;

public static class AuthAccountRoutes
{
    private const string _verificationAcceptedMessage =
        "If your email address requires verification, a verification link has been sent.";

    private const string _passwordResetAcceptedMessage =
        "If an account exists for that email address, a password reset link has been sent.";

    private const string _invalidTokenMessage = "Invalid or expired token.";

    private static readonly Uri _defaultBaseUri = new("https://kern.playground.local");

    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        routes.MapPost(
            "/auth/email/verification-notification",
            static async (
                HttpContext httpContext,
                IPlaygroundUserStore userStore,
                IKernAuthTokenManager tokenManager,
                IKernMailer mailer,
                KernAuthOptions authOptions,
                CancellationToken cancellationToken) =>
            {
                AuthUserSummary? currentUser = AuthHandler.GetCurrentUser(httpContext.User);
                if (currentUser is null)
                {
                    return Results.Unauthorized();
                }

                PlaygroundUserRecord? user = await userStore.FindByIdAsync(currentUser.Id, cancellationToken);
                if (user is not null && user.EmailVerifiedAt is null)
                {
                    IssuedAuthToken issued = await tokenManager.IssueEmailVerificationTokenAsync(
                        user.Id,
                        cancellationToken: cancellationToken);

                    Uri actionUrl = BuildActionUrl("/verify-email", issued.PlaintextToken);
                    _ = await mailer.SendTemplateAsync<VerifyEmailMessage>(
                        new KernMailTemplateMessage
                        {
                            To = [new KernMailAddress(user.Email, user.Name)],
                            Subject = "Verify your email address",
                        },
                        new Dictionary<string, object?>
                        {
                            ["UserName"] = user.Name,
                            ["ActionUrl"] = actionUrl.AbsoluteUri,
                            ["ExpiresInText"] = FormatLifetime(authOptions.EmailVerificationTokenLifetime),
                        },
                        cancellationToken: cancellationToken);
                }

                return Results.Accepted(value: new
                {
                    accepted = true,
                    message = _verificationAcceptedMessage,
                });
            })
            .RequireAuthorization()
            .RequireRateLimiting("auth-email-verify")
            .WithName("api.auth.email.verificationNotification");

        routes.MapPost(
            "/auth/email/verify",
            static async (
                VerifyEmailRequest request,
                IPlaygroundUserStore userStore,
                IKernAuthTokenManager tokenManager,
                TimeProvider timeProvider,
                CancellationToken cancellationToken) =>
            {
                AuthTokenConsumeResult result = await tokenManager.ConsumeEmailVerificationTokenAsync(
                    request.Token,
                    cancellationToken);

                if (!result.Succeeded || result.UserId is null)
                {
                    return Results.Json(
                        new { error = _invalidTokenMessage },
                        statusCode: StatusCodes.Status400BadRequest);
                }

                bool updated = await userStore.MarkEmailVerifiedAsync(
                    result.UserId,
                    timeProvider.GetUtcNow(),
                    cancellationToken);

                if (!updated)
                {
                    return Results.Json(
                        new { error = _invalidTokenMessage },
                        statusCode: StatusCodes.Status400BadRequest);
                }

                return Results.Ok(new { verified = true });
            })
            .RequireRateLimiting("auth-email-verify")
            .WithName("api.auth.email.verify");

        routes.MapPost(
            "/auth/password/forgot",
            static async (
                ForgotPasswordRequest request,
                IPlaygroundUserStore userStore,
                IKernAuthTokenManager tokenManager,
                IKernMailer mailer,
                KernAuthOptions authOptions,
                CancellationToken cancellationToken) =>
            {
                PlaygroundUserRecord? user = await userStore.FindByEmailAsync(request.Email, cancellationToken);
                if (user is not null)
                {
                    IssuedAuthToken issued = await tokenManager.IssuePasswordResetTokenAsync(
                        user.Id,
                        cancellationToken: cancellationToken);

                    Uri actionUrl = BuildActionUrl("/reset-password", issued.PlaintextToken);
                    _ = await mailer.SendTemplateAsync<PasswordResetEmail>(
                        new KernMailTemplateMessage
                        {
                            To = [new KernMailAddress(user.Email, user.Name)],
                            Subject = "Reset your password",
                        },
                        new Dictionary<string, object?>
                        {
                            ["UserName"] = user.Name,
                            ["ActionUrl"] = actionUrl.AbsoluteUri,
                            ["ExpiresInText"] = FormatLifetime(authOptions.PasswordResetTokenLifetime),
                        },
                        cancellationToken: cancellationToken);
                }

                // Always return the same status and payload shape regardless of whether the email exists (Rule 14).
                return Results.Accepted(value: new
                {
                    accepted = true,
                    message = _passwordResetAcceptedMessage,
                });
            })
            .RequireRateLimiting("auth-password-reset")
            .WithName("api.auth.password.forgot");

        routes.MapPost(
            "/auth/password/reset",
            static async (
                ResetPasswordRequest request,
                IPlaygroundUserStore userStore,
                IKernAuthTokenManager tokenManager,
                CancellationToken cancellationToken) =>
            {
                bool passwordUpdated = false;
                AuthTokenConsumeResult result = await tokenManager.CompletePasswordResetAsync(
                    request.Token,
                    async (userId, ct) =>
                    {
                        passwordUpdated = await userStore.UpdatePasswordAsync(userId, request.NewPassword, ct);
                    },
                    cancellationToken);

                if (!result.Succeeded || !passwordUpdated)
                {
                    return Results.Json(
                        new { error = _invalidTokenMessage },
                        statusCode: StatusCodes.Status400BadRequest);
                }

                return Results.Ok(new { reset = true });
            })
            .RequireRateLimiting("auth-password-reset")
            .WithName("api.auth.password.reset");
    }

    private static Uri BuildActionUrl(string path, string plaintextToken)
    {
        // Never build emailed security links from an untrusted Host header.
        string? configuredBase = Environment.GetEnvironmentVariable("PUBLIC_BASE_URL");
        Uri baseUri = _defaultBaseUri;
        if (!string.IsNullOrWhiteSpace(configuredBase))
        {
            if (!Uri.TryCreate(configuredBase, UriKind.Absolute, out Uri? parsed)
                || (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
                || !string.IsNullOrEmpty(parsed.UserInfo))
            {
                // Never echo the raw value in case it contains embedded credentials (Rule 14).
                throw new InvalidOperationException(
                    "PUBLIC_BASE_URL must be an absolute HTTP or HTTPS URI without embedded credentials.");
            }

            baseUri = parsed;
        }

        Uri relative = new($"{path}?token={Uri.EscapeDataString(plaintextToken)}", UriKind.Relative);
        return new Uri(baseUri, relative);
    }

    private static string FormatLifetime(TimeSpan lifetime)
    {
        if (lifetime.TotalHours >= 1 && lifetime.TotalHours % 1 == 0)
        {
            int hours = (int)lifetime.TotalHours;
            return hours == 1 ? "1 hour" : $"{hours} hours";
        }

        int minutes = Math.Max(1, (int)Math.Ceiling(lifetime.TotalMinutes));
        return minutes == 1 ? "1 minute" : $"{minutes} minutes";
    }
}
