using Kern.Verify;
using Microsoft.AspNetCore.Http;

namespace Kern.Playground.Verify;

public static class AuthSecurityVerification
{
    public static void ConfigureAuthMatrix(KernAuthMatrixOptions matrix)
    {
        ArgumentNullException.ThrowIfNull(matrix);

        matrix.RequireAuthenticated("GET", "/api/auth/security", expectedStatus: StatusCodes.Status200OK);
        matrix.RequireAuthenticated(
            "POST",
            "/api/auth/step-up",
            expectedStatus: StatusCodes.Status401Unauthorized,
            requestBody: """{"password":"wrong-password"}""");
        matrix.RequireAuthenticated(
            "POST",
            "/api/auth/step-up/check",
            expectedStatus: StatusCodes.Status403Forbidden);
        matrix.RequireAuthenticated(
            "POST",
            "/api/auth/totp/enroll",
            expectedStatus: StatusCodes.Status403Forbidden);
        matrix.RequireAuthenticated(
            "POST",
            "/api/auth/totp/confirm",
            expectedStatus: StatusCodes.Status400BadRequest,
            requestBody: """{"code":"000000"}""");
        matrix.RequireAuthenticated(
            "POST",
            "/api/auth/totp/verify",
            expectedStatus: StatusCodes.Status400BadRequest,
            requestBody: """{"code":"000000"}""");
        matrix.RequireAuthenticated(
            "POST",
            "/api/auth/totp/recovery",
            expectedStatus: StatusCodes.Status400BadRequest,
            requestBody: """{"code":"AAAA-BBBB-CCCC-DDDD"}""");
        matrix.RequireAuthenticated(
            "POST",
            "/api/auth/totp/recovery/regenerate",
            expectedStatus: StatusCodes.Status403Forbidden);
        matrix.RequireAuthenticated(
            "DELETE",
            "/api/auth/totp",
            expectedStatus: StatusCodes.Status403Forbidden);
        matrix.RequireAuthenticated(
            "POST",
            "/api/auth/passkeys/register/options",
            expectedStatus: StatusCodes.Status403Forbidden);
        matrix.RequireAuthenticated(
            "POST",
            "/api/auth/passkeys/register",
            expectedStatus: StatusCodes.Status403Forbidden,
            requestBody: """{"challengeHandle":"invalid","credentialJson":"{}"}""");
        matrix.AllowAnonymous(
            "POST",
            "/api/auth/passkeys/assert/options",
            expectedStatus: StatusCodes.Status200OK,
            requestBody: """{}""");
        matrix.AllowAnonymous(
            "POST",
            "/api/auth/passkeys/assert",
            expectedStatus: StatusCodes.Status401Unauthorized,
            requestBody: """{"challengeHandle":"invalid","credentialJson":"{}"}""");
        matrix.RequireAuthenticated(
            "DELETE",
            "/api/auth/passkeys/{credentialId}",
            samplePath: "/api/auth/passkeys/AQID",
            expectedStatus: StatusCodes.Status403Forbidden);
    }
}
