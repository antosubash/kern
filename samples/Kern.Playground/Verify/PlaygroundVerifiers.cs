using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kern.Playground.Models;
using Kern.Verify;

namespace Kern.Playground.Verify;

public static class PlaygroundVerification
{
    public static void Configure(KernVerifyOptions verify)
    {
        ArgumentNullException.ThrowIfNull(verify);

        verify.AddVerifier(new TasksFeatureVerifier());
        verify.AddVerifier(new SsrFeatureVerifier());
        verify.AddVerifier(new StorageFeatureVerifier());

        string specDir = Path.Combine(AppContext.BaseDirectory, "Verify");
        if (Directory.Exists(specDir))
        {
            verify.AddSpecDirectory(specDir);
        }

        verify.ConfigureAuthMatrix(static matrix =>
        {
            matrix.RequireCompleteCoverage = true;

            matrix.AddPersona("member", static persona =>
            {
                persona.UserId = "verify-member";
                persona.DisplayName = "Verify Member";
                persona.Roles.Add("Member");
            });

            matrix.AddPersona("admin", static persona =>
            {
                persona.UserId = "verify-admin";
                persona.DisplayName = "Verify Admin";
                persona.Roles.Add("Admin");
            });

            // Public Web routes
            matrix.AllowAnonymous("GET", "/", expectInertia: true);
            matrix.AllowAnonymous("GET", "/login", expectInertia: true);
            matrix.AllowAnonymous("POST", "/login", expectedStatus: StatusCodes.Status400BadRequest);
            matrix.AllowAnonymous("GET", "/tasks", expectInertia: true);
            matrix.AllowAnonymous("POST", "/tasks", expectedStatus: StatusCodes.Status400BadRequest);
            matrix.AllowAnonymous("GET", "/assistant", expectInertia: true);
            matrix.AllowAnonymous("GET", "/ssr");
            matrix.AllowAnonymous("GET", "/inspire");

            // Protected Web routes
            matrix.RequireAuthenticated("GET", "/account", expectedStatus: StatusCodes.Status200OK, expectInertia: true);

            // Public API routes
            matrix.AllowAnonymous("GET", "/api/ping", expectedStatus: StatusCodes.Status200OK);
            matrix.AllowAnonymous("GET", "/api/inspire", expectedStatus: StatusCodes.Status200OK);
            matrix.AllowAnonymous("GET", "/api/tasks", expectedStatus: StatusCodes.Status200OK);
            matrix.AllowAnonymous("GET", "/api/tasks/stats", expectedStatus: StatusCodes.Status200OK);
            matrix.AllowAnonymous(
                "POST",
                "/api/tasks",
                expectedStatus: StatusCodes.Status201Created,
                requestBody: """{"title":"Auth matrix smoke task"}""");
            matrix.AllowAnonymous(
                "POST",
                "/api/tasks/{id:int}/approval",
                samplePath: "/api/tasks/999999/approval",
                expectedStatus: StatusCodes.Status404NotFound);
            matrix.AllowAnonymous(
                "GET",
                "/api/workflows/{runId:guid}",
                samplePath: $"/api/workflows/{Guid.Empty}",
                expectedStatus: StatusCodes.Status404NotFound);
            matrix.AllowAnonymous(
                "POST",
                "/api/assistant/runs",
                expectedStatus: StatusCodes.Status202Accepted,
                requestBody: """{"prompt":"List tasks"}""");
            matrix.AllowAnonymous(
                "POST",
                "/api/assistant/approvals/{tokenId}",
                samplePath: $"/api/assistant/approvals/{Guid.Empty:N}",
                expectedStatus: StatusCodes.Status404NotFound,
                requestBody: """{"decisions":[{"requestId":"req-1","approved":true}]}""");
            matrix.AllowAnonymous(
                "POST",
                "/api/workflows/tokens/{tokenId}",
                samplePath: $"/api/workflows/tokens/{Guid.Empty:N}",
                expectedStatus: StatusCodes.Status404NotFound,
                requestBody: """{"approved":true,"note":"verify"}""");
            matrix.AllowAnonymous(
                "POST",
                "/api/auth/login",
                expectedStatus: StatusCodes.Status401Unauthorized,
                requestBody: """{"email":"unknown@example.com","password":"wrong-password"}""");
            matrix.AllowAnonymous(
                "POST",
                "/api/storage/files",
                expectedStatus: StatusCodes.Status400BadRequest);
            matrix.AllowAnonymous(
                "GET",
                "/api/storage/files/{*key}",
                samplePath: "/api/storage/files/nonexistent-auth-matrix.txt",
                expectedStatus: StatusCodes.Status404NotFound);
            matrix.AllowAnonymous(
                "GET",
                "/api/storage/metadata/{*key}",
                samplePath: "/api/storage/metadata/nonexistent-auth-matrix.txt",
                expectedStatus: StatusCodes.Status404NotFound);
            matrix.AllowAnonymous(
                "DELETE",
                "/api/storage/files/{*key}",
                samplePath: "/api/storage/files/nonexistent-auth-matrix.txt",
                expectedStatus: StatusCodes.Status404NotFound);

            // Authenticated & Role-Protected API routes
            matrix.RequireAuthenticated("GET", "/api/me", expectedStatus: StatusCodes.Status200OK);
            matrix.RequireAuthenticated("GET", "/api/auth/me", expectedStatus: StatusCodes.Status200OK);
            matrix.RequireAuthenticated("GET", "/api/auth/sessions", expectedStatus: StatusCodes.Status200OK);
            matrix.RequireAuthenticated(
                "DELETE",
                "/api/auth/sessions/{sessionId:guid}",
                samplePath: $"/api/auth/sessions/{Guid.Empty}",
                expectedStatus: StatusCodes.Status404NotFound);
            matrix.RequireAuthenticated("GET", "/api/auth/tokens", expectedStatus: StatusCodes.Status200OK);
            matrix.RequireAuthenticated(
                "POST",
                "/api/auth/tokens",
                expectedStatus: StatusCodes.Status201Created,
                requestBody: """{"name":"Auth matrix smoke token","scopes":["tasks:read"]}""");
            matrix.RequireAuthenticated(
                "DELETE",
                "/api/auth/tokens/{tokenId:guid}",
                samplePath: $"/api/auth/tokens/{Guid.Empty}",
                expectedStatus: StatusCodes.Status404NotFound);
            matrix.RequireAuthenticated("GET", "/api/tokens/verify", expectedStatus: StatusCodes.Status200OK);
            matrix.RequireRoles("GET", "/api/admin/audit", ["Admin"], expectedStatus: StatusCodes.Status200OK);

            // Keep session-revoking routes last so persona cookies remain valid for earlier checks.
            matrix.RequireAuthenticated("POST", "/api/auth/sessions/revoke-all", expectedStatus: StatusCodes.Status200OK);
            matrix.AllowAnonymous("POST", "/logout", expectedStatus: StatusCodes.Status302Found);
            matrix.AllowAnonymous("POST", "/api/auth/logout", expectedStatus: StatusCodes.Status200OK);
        });
    }
}

public sealed class TasksFeatureVerifier : IKernVerifier
{
    public string Feature => "tasks";

    public string Name => "tasks:api-roundtrip";

    public string Description => "Verifies creating and listing tasks via /api/tasks";

    public VerifyCategory Category => VerifyCategory.Feature;

    public async Task<VerifyOutcome> VerifyAsync(KernVerifyContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        const string title = "Verify framework roundtrip task";
        using HttpResponseMessage createResponse = await context.Http.PostAsJsonAsync(
            "/api/tasks",
            new { title, notes = "created by TasksFeatureVerifier" },
            cancellationToken);

        context.Evidence.Add("createStatus", (int)createResponse.StatusCode);
        if (createResponse.StatusCode != HttpStatusCode.Created)
        {
            return VerifyOutcome.Fail($"POST /api/tasks returned {(int)createResponse.StatusCode} instead of 201.");
        }

        using HttpResponseMessage listResponse = await context.Http.GetAsync(
            new Uri("/api/tasks", UriKind.Relative),
            cancellationToken);
        context.Evidence.Add("listStatus", (int)listResponse.StatusCode);
        if (listResponse.StatusCode != HttpStatusCode.OK)
        {
            return VerifyOutcome.Fail($"GET /api/tasks returned {(int)listResponse.StatusCode} instead of 200.");
        }

        string json = await listResponse.Content.ReadAsStringAsync(cancellationToken);
        using JsonDocument doc = JsonDocument.Parse(json);
        bool found = doc.RootElement.EnumerateArray().Any(item =>
            item.TryGetProperty("title", out JsonElement titleProp)
            && string.Equals(titleProp.GetString(), title, StringComparison.Ordinal));

        return found
            ? VerifyOutcome.Pass("Task created and returned by GET /api/tasks.")
            : VerifyOutcome.Fail("Created task was not found in GET /api/tasks response.");
    }
}

public sealed class SsrFeatureVerifier : IKernVerifier
{
    public string Feature => "ssr";

    public string Name => "ssr:home-renders";

    public string Description => "Verifies Blazor SSR /ssr route renders HTML with HTTP 200";

    public VerifyCategory Category => VerifyCategory.Feature;

    public async Task<VerifyOutcome> VerifyAsync(KernVerifyContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        using HttpResponseMessage response = await context.Http.GetAsync(
            new Uri("/ssr", UriKind.Relative),
            cancellationToken);
        context.Evidence.Add("statusCode", (int)response.StatusCode);

        if (response.StatusCode != HttpStatusCode.OK)
        {
            return VerifyOutcome.Fail($"GET /ssr returned {(int)response.StatusCode} instead of 200.");
        }

        string html = await response.Content.ReadAsStringAsync(cancellationToken);
        bool hasHtml = html.Contains("<html", StringComparison.OrdinalIgnoreCase);
        context.Evidence.Add("contentLength", html.Length);

        return hasHtml
            ? VerifyOutcome.Pass("GET /ssr rendered valid HTML with HTTP 200.")
            : VerifyOutcome.Fail("GET /ssr response did not contain an HTML document.");
    }
}

public sealed class StorageFeatureVerifier : IKernVerifier
{
    public string Feature => "storage";

    public string Name => "storage:api-roundtrip";

    public string Description => "Verifies uploading, reading metadata, downloading, and deleting a file via /api/storage";

    public VerifyCategory Category => VerifyCategory.Feature;

    public async Task<VerifyOutcome> VerifyAsync(KernVerifyContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        const string key = "verify/hello.txt";
        const string payload = "hello from Kern.Storage verifier";

        using StringContent uploadBody = new(payload, System.Text.Encoding.UTF8, "text/plain");
        using HttpResponseMessage uploadResponse = await context.Http.PostAsync(
            new Uri($"/api/storage/files?key={Uri.EscapeDataString(key)}", UriKind.Relative),
            uploadBody,
            cancellationToken);

        context.Evidence.Add("uploadStatus", (int)uploadResponse.StatusCode);
        if (uploadResponse.StatusCode != HttpStatusCode.Created)
        {
            return VerifyOutcome.Fail($"POST /api/storage/files returned {(int)uploadResponse.StatusCode} instead of 201.");
        }

        using HttpResponseMessage downloadResponse = await context.Http.GetAsync(
            new Uri($"/api/storage/files/{key}", UriKind.Relative),
            cancellationToken);
        context.Evidence.Add("downloadStatus", (int)downloadResponse.StatusCode);
        if (downloadResponse.StatusCode != HttpStatusCode.OK)
        {
            return VerifyOutcome.Fail($"GET /api/storage/files/{key} returned {(int)downloadResponse.StatusCode} instead of 200.");
        }

        string downloaded = await downloadResponse.Content.ReadAsStringAsync(cancellationToken);
        if (!string.Equals(downloaded, payload, StringComparison.Ordinal))
        {
            return VerifyOutcome.Fail("Downloaded file contents did not match uploaded payload.");
        }

        using HttpResponseMessage deleteResponse = await context.Http.DeleteAsync(
            new Uri($"/api/storage/files/{key}", UriKind.Relative),
            cancellationToken);
        context.Evidence.Add("deleteStatus", (int)deleteResponse.StatusCode);

        return deleteResponse.StatusCode == HttpStatusCode.OK
            ? VerifyOutcome.Pass("Uploaded, downloaded, and deleted file cleanly via /api/storage.")
            : VerifyOutcome.Fail($"DELETE /api/storage/files/{key} returned {(int)deleteResponse.StatusCode} instead of 200.");
    }
}
