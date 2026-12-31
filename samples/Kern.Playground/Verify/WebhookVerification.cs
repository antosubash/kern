using Kern.Verify;

namespace Kern.Playground.Verify;

public static class WebhookVerification
{
    public static void ConfigureAuthMatrix(KernAuthMatrixOptions matrix)
    {
        ArgumentNullException.ThrowIfNull(matrix);

        matrix.RequireAuthenticated("GET", "/api/webhooks/endpoints", expectedStatus: StatusCodes.Status200OK);
        matrix.RequireAuthenticated(
            "POST",
            "/api/webhooks/endpoints",
            expectedStatus: StatusCodes.Status400BadRequest,
            requestBody: "{}");
        matrix.RequireAuthenticated(
            "DELETE",
            "/api/webhooks/endpoints/{id:guid}",
            samplePath: $"/api/webhooks/endpoints/{Guid.Empty}",
            expectedStatus: StatusCodes.Status404NotFound);
        matrix.RequireAuthenticated("GET", "/api/webhooks/deliveries", expectedStatus: StatusCodes.Status200OK);
        // Unsigned requests to the incoming webhook endpoint must fail closed with 401.
        matrix.AllowAnonymous(
            "POST",
            "/api/webhooks/incoming",
            expectedStatus: StatusCodes.Status401Unauthorized,
            requestBody: """{"eventType":"task.completed"}""");
    }
}
