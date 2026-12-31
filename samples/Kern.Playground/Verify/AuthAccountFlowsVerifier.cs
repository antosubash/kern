using System.Net;
using System.Net.Http.Json;
using Kern.Auth;
using Kern.Playground.Services;
using Kern.Verify;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Playground.Verify;

public sealed class AuthAccountFlowsVerifier : IKernVerifier
{
    public string Feature => "auth";

    public string Name => "auth:account-flows";

    public string Description => "Verifies anti-enumeration forgot password, email verification, cross-purpose rejection, and password reset flows";

    public VerifyCategory Category => VerifyCategory.Feature;

    public async Task<VerifyOutcome> VerifyAsync(KernVerifyContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        IKernAuthTokenManager tokenManager = context.Services.GetRequiredService<IKernAuthTokenManager>();
        IPlaygroundUserStore userStore = context.Services.GetRequiredService<IPlaygroundUserStore>();

        using HttpResponseMessage knownForgot = await context.Http.PostAsJsonAsync(
            new Uri("/api/auth/password/forgot", UriKind.Relative),
            new { email = PlaygroundUserStore.DemoEmail },
            cancellationToken);
        using HttpResponseMessage unknownForgot = await context.Http.PostAsJsonAsync(
            new Uri("/api/auth/password/forgot", UriKind.Relative),
            new { email = "nonexistent-verify@example.com" },
            cancellationToken);

        string knownBody = await knownForgot.Content.ReadAsStringAsync(cancellationToken);
        string unknownBody = await unknownForgot.Content.ReadAsStringAsync(cancellationToken);

        context.Evidence.Add("knownForgotStatus", (int)knownForgot.StatusCode);
        context.Evidence.Add("unknownForgotStatus", (int)unknownForgot.StatusCode);

        if (knownForgot.StatusCode != HttpStatusCode.Accepted
            || unknownForgot.StatusCode != HttpStatusCode.Accepted
            || !string.Equals(knownBody, unknownBody, StringComparison.Ordinal))
        {
            return VerifyOutcome.Fail("POST /api/auth/password/forgot did not return identical 202 Accepted responses.");
        }

        IssuedAuthToken verifyIssued = await tokenManager.IssueEmailVerificationTokenAsync(
            "demo-user",
            cancellationToken: cancellationToken);

        using HttpResponseMessage verifyOk = await context.Http.PostAsJsonAsync(
            new Uri("/api/auth/email/verify", UriKind.Relative),
            new { token = verifyIssued.PlaintextToken },
            cancellationToken);
        context.Evidence.Add("verifyStatus", (int)verifyOk.StatusCode);
        if (verifyOk.StatusCode != HttpStatusCode.OK)
        {
            return VerifyOutcome.Fail($"POST /api/auth/email/verify returned {(int)verifyOk.StatusCode} instead of 200.");
        }

        using HttpResponseMessage verifyReplay = await context.Http.PostAsJsonAsync(
            new Uri("/api/auth/email/verify", UriKind.Relative),
            new { token = verifyIssued.PlaintextToken },
            cancellationToken);
        context.Evidence.Add("verifyReplayStatus", (int)verifyReplay.StatusCode);
        if (verifyReplay.StatusCode != HttpStatusCode.BadRequest)
        {
            return VerifyOutcome.Fail($"Replayed email verification returned {(int)verifyReplay.StatusCode} instead of 400.");
        }

        IssuedAuthToken resetIssued = await tokenManager.IssuePasswordResetTokenAsync(
            "demo-user",
            cancellationToken: cancellationToken);

        using HttpResponseMessage wrongPurpose = await context.Http.PostAsJsonAsync(
            new Uri("/api/auth/email/verify", UriKind.Relative),
            new { token = resetIssued.PlaintextToken },
            cancellationToken);
        context.Evidence.Add("wrongPurposeStatus", (int)wrongPurpose.StatusCode);
        if (wrongPurpose.StatusCode != HttpStatusCode.BadRequest)
        {
            return VerifyOutcome.Fail($"Cross-purpose token accepted by email verify ({(int)wrongPurpose.StatusCode}).");
        }

        string? configuredSeed = Environment.GetEnvironmentVariable("PLAYGROUND_DEMO_PASSWORD");
        string originalPassword = string.IsNullOrWhiteSpace(configuredSeed) ? "kern-demo-pass" : configuredSeed;

        try
        {
            using HttpResponseMessage resetOk = await context.Http.PostAsJsonAsync(
                new Uri("/api/auth/password/reset", UriKind.Relative),
                new { token = resetIssued.PlaintextToken, newPassword = "verified-temp-password" },
                cancellationToken);
            context.Evidence.Add("resetStatus", (int)resetOk.StatusCode);
            if (resetOk.StatusCode != HttpStatusCode.OK)
            {
                return VerifyOutcome.Fail($"POST /api/auth/password/reset returned {(int)resetOk.StatusCode} instead of 200.");
            }

            using HttpResponseMessage resetReplay = await context.Http.PostAsJsonAsync(
                new Uri("/api/auth/password/reset", UriKind.Relative),
                new { token = resetIssued.PlaintextToken, newPassword = "another-temp-password" },
                cancellationToken);
            context.Evidence.Add("resetReplayStatus", (int)resetReplay.StatusCode);
            if (resetReplay.StatusCode != HttpStatusCode.BadRequest)
            {
                return VerifyOutcome.Fail($"Replayed password reset returned {(int)resetReplay.StatusCode} instead of 400.");
            }
        }
        finally
        {
            _ = await userStore.UpdatePasswordAsync("demo-user", originalPassword, cancellationToken);
        }

        return VerifyOutcome.Pass("Verified anti-enumeration, email verification, cross-purpose rejection, and password reset flows.");
    }
}
