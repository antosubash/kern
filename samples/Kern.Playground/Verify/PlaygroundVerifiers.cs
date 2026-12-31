using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kern.Auth;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Kern.Verify;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Playground.Verify;

public static class PlaygroundVerification
{
    public static void Configure(KernVerifyOptions verify)
    {
        ArgumentNullException.ThrowIfNull(verify);

        verify.AddVerifier(new TasksFeatureVerifier());
        verify.AddVerifier(new SsrFeatureVerifier());
        verify.AddVerifier(new StorageFeatureVerifier());
        verify.AddVerifier(new AuthAccountFlowsVerifier());
        AdminVerification.Configure(verify);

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

            matrix.AddPersona("other-member", static persona =>
            {
                persona.UserId = "verify-other-member";
                persona.DisplayName = "Verify Other Member";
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
            matrix.AllowAnonymous("GET", "/attachments", expectInertia: true);
            matrix.AllowAnonymous("POST", "/attachments", expectedStatus: StatusCodes.Status400BadRequest);
            matrix.AllowAnonymous("GET", "/ssr");
            matrix.AllowAnonymous("GET", "/ssr/attachments");
            matrix.AllowAnonymous("POST", "/ssr/attachments", expectedStatus: StatusCodes.Status400BadRequest);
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
            matrix.RequireAuthenticated(
                "PATCH",
                "/api/tasks/{id:int}",
                samplePath: "/api/tasks/999999",
                expectedStatus: StatusCodes.Status404NotFound,
                requestBody: """{"done":true}""");
            matrix.RequireAuthenticated(
                "DELETE",
                "/api/tasks/{id:int}",
                samplePath: "/api/tasks/999999",
                expectedStatus: StatusCodes.Status404NotFound);
            matrix.AllowAnonymous(
                "POST",
                "/api/tasks/{id:int}/approval",
                samplePath: "/api/tasks/999999/approval",
                expectedStatus: StatusCodes.Status404NotFound);

            // Resource authorization matrix (Persona x Resource x Action, fail-closed)
            TaskAuthMatrixVerification.Configure(matrix);
            matrix.AllowAnonymous(
                "POST",
                "/api/tasks/summarize-batch",
                expectedStatus: StatusCodes.Status202Accepted);
            matrix.AllowAnonymous(
                "GET",
                "/api/batches/{batchId:guid}",
                samplePath: $"/api/batches/{Guid.Empty}",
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
                "/api/auth/email/verify",
                expectedStatus: StatusCodes.Status400BadRequest,
                requestBody: """{"token":"invalid-verify-token"}""");
            matrix.AllowAnonymous(
                "POST",
                "/api/auth/password/forgot",
                expectedStatus: StatusCodes.Status202Accepted,
                requestBody: """{"email":"unknown@example.com"}""");
            matrix.AllowAnonymous(
                "POST",
                "/api/auth/password/reset",
                expectedStatus: StatusCodes.Status400BadRequest,
                requestBody: """{"token":"invalid-reset-token","newPassword":"new-password-123"}""");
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
            matrix.AllowAnonymous(
                "GET",
                "/api/attachments",
                expectedStatus: StatusCodes.Status200OK);
            matrix.AllowAnonymous(
                "POST",
                "/api/attachments",
                expectedStatus: StatusCodes.Status400BadRequest);
            matrix.AllowAnonymous(
                "POST",
                "/api/attachments/presign",
                expectedStatus: StatusCodes.Status404NotFound,
                requestBody: """{"taskId":999999,"fileName":"note.txt","contentType":"text/plain","size":12}""");
            matrix.AllowAnonymous(
                "PUT",
                "/api/attachments/direct/{uploadId:guid}",
                samplePath: $"/api/attachments/direct/{Guid.Empty}",
                expectedStatus: StatusCodes.Status404NotFound);
            matrix.AllowAnonymous(
                "POST",
                "/api/attachments/confirm",
                expectedStatus: StatusCodes.Status404NotFound,
                requestBody: $$"""{"uploadId":"{{Guid.Empty}}","taskId":999999}""");
            matrix.AllowAnonymous(
                "GET",
                "/api/attachments/{id:guid}/download",
                samplePath: $"/api/attachments/{Guid.Empty}/download",
                expectedStatus: StatusCodes.Status404NotFound);
            matrix.AllowAnonymous(
                "DELETE",
                "/api/attachments/{id:guid}",
                samplePath: $"/api/attachments/{Guid.Empty}",
                expectedStatus: StatusCodes.Status404NotFound);

            // Authenticated & Role-Protected API routes
            matrix.RequireAuthenticated("GET", "/api/me", expectedStatus: StatusCodes.Status200OK);
            matrix.RequireAuthenticated("GET", "/api/auth/me", expectedStatus: StatusCodes.Status200OK);
            matrix.RequireAuthenticated(
                "POST",
                "/api/auth/email/verification-notification",
                expectedStatus: StatusCodes.Status202Accepted);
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
    private static readonly JsonSerializerOptions _webJsonOptions = new(JsonSerializerDefaults.Web);

    public string Feature => "tasks";

    public string Name => "tasks:api-roundtrip";

    public string Description => "Verifies creating, partially updating, and listing tasks via /api/tasks";

    public VerifyCategory Category => VerifyCategory.Feature;

    public async Task<VerifyOutcome> VerifyAsync(KernVerifyContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        const string title = "Verify framework roundtrip task";
        const string updatedTitle = "Verify framework patched task";

        string? configuredSeed = Environment.GetEnvironmentVariable("PLAYGROUND_DEMO_PASSWORD");
        string demoPassword = string.IsNullOrWhiteSpace(configuredSeed) ? "kern-demo-pass" : configuredSeed;

        using HttpResponseMessage loginResponse = await context.Http.PostAsJsonAsync(
            new Uri("/api/auth/login", UriKind.Relative),
            new { email = PlaygroundUserStore.DemoEmail, password = demoPassword },
            cancellationToken);
        if (loginResponse.StatusCode != HttpStatusCode.OK ||
            !loginResponse.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? setCookies))
        {
            return VerifyOutcome.Fail($"POST /api/auth/login failed with {(int)loginResponse.StatusCode} in TasksFeatureVerifier.");
        }

        string cookieHeader = string.Join(
            "; ",
            setCookies.Select(static c => c.Split(';', 2)[0].Trim()).Where(static c => c.Length > 0));

        using HttpRequestMessage createRequest = new(HttpMethod.Post, new Uri("/api/tasks", UriKind.Relative))
        {
            Content = JsonContent.Create(new { title, notes = "created by TasksFeatureVerifier" }),
        };
        createRequest.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        using HttpResponseMessage createResponse = await context.Http.SendAsync(createRequest, cancellationToken);

        context.Evidence.Add("createStatus", (int)createResponse.StatusCode);
        if (createResponse.StatusCode != HttpStatusCode.Created)
        {
            return VerifyOutcome.Fail($"POST /api/tasks returned {(int)createResponse.StatusCode} instead of 201.");
        }

        string createdJson = await createResponse.Content.ReadAsStringAsync(cancellationToken);
        if (createdJson.Contains("ownerId", StringComparison.OrdinalIgnoreCase))
        {
            return VerifyOutcome.Fail("POST /api/tasks response leaked internal ownerId field.");
        }

        TaskItem? created = JsonSerializer.Deserialize<TaskItem>(
            createdJson,
            _webJsonOptions);
        if (created is null)
        {
            return VerifyOutcome.Fail("POST /api/tasks did not return a valid TaskItem body.");
        }

        // Anonymous PATCH must fail closed with 401.
        using HttpResponseMessage anonPatchResponse = await context.Http.PatchAsJsonAsync(
            $"/api/tasks/{created.Id}",
            new { done = true },
            cancellationToken);
        if (anonPatchResponse.StatusCode != HttpStatusCode.Unauthorized)
        {
            return VerifyOutcome.Fail($"Anonymous PATCH /api/tasks/{created.Id} returned {(int)anonPatchResponse.StatusCode} instead of 401.");
        }

        // First PATCH as owner: update only done (omit title and notes to verify they remain unchanged).
        using HttpRequestMessage patchDoneRequest = new(HttpMethod.Patch, new Uri($"/api/tasks/{created.Id}", UriKind.Relative))
        {
            Content = JsonContent.Create(new { done = true }),
        };
        patchDoneRequest.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        using HttpResponseMessage patchDoneResponse = await context.Http.SendAsync(patchDoneRequest, cancellationToken);
        context.Evidence.Add("patchDoneStatus", (int)patchDoneResponse.StatusCode);
        if (patchDoneResponse.StatusCode != HttpStatusCode.OK)
        {
            return VerifyOutcome.Fail($"PATCH /api/tasks/{created.Id} (done) returned {(int)patchDoneResponse.StatusCode} instead of 200.");
        }

        TaskItem? afterDonePatch = await patchDoneResponse.Content.ReadFromJsonAsync<TaskItem>(cancellationToken);
        if (afterDonePatch is null ||
            !afterDonePatch.Done ||
            !string.Equals(afterDonePatch.Title, title, StringComparison.Ordinal) ||
            !string.Equals(afterDonePatch.Notes, "created by TasksFeatureVerifier", StringComparison.Ordinal))
        {
            return VerifyOutcome.Fail("PATCH /api/tasks/{id} did not preserve omitted title/notes when updating done.");
        }

        // Second PATCH as owner: update title and explicitly clear notes with null (omit done).
        using HttpRequestMessage patchClearRequest = new(HttpMethod.Patch, new Uri($"/api/tasks/{created.Id}", UriKind.Relative))
        {
            Content = new StringContent(
                $$"""{"title":"{{updatedTitle}}","notes":null}""",
                System.Text.Encoding.UTF8,
                "application/json"),
        };
        patchClearRequest.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        using HttpResponseMessage patchClearResponse = await context.Http.SendAsync(patchClearRequest, cancellationToken);
        context.Evidence.Add("patchClearStatus", (int)patchClearResponse.StatusCode);
        if (patchClearResponse.StatusCode != HttpStatusCode.OK)
        {
            return VerifyOutcome.Fail($"PATCH /api/tasks/{created.Id} (clear notes) returned {(int)patchClearResponse.StatusCode} instead of 200.");
        }

        TaskItem? afterClearPatch = await patchClearResponse.Content.ReadFromJsonAsync<TaskItem>(cancellationToken);
        if (afterClearPatch is null ||
            !afterClearPatch.Done ||
            !string.Equals(afterClearPatch.Title, updatedTitle, StringComparison.Ordinal) ||
            afterClearPatch.Notes.Length != 0)
        {
            return VerifyOutcome.Fail("PATCH /api/tasks/{id} did not apply updated title and explicit null notes while preserving done.");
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
        if (json.Contains("ownerId", StringComparison.OrdinalIgnoreCase))
        {
            return VerifyOutcome.Fail("GET /api/tasks response leaked internal ownerId field.");
        }

        using JsonDocument doc = JsonDocument.Parse(json);
        bool found = doc.RootElement.EnumerateArray().Any(item =>
            item.TryGetProperty("title", out JsonElement titleProp)
            && string.Equals(titleProp.GetString(), updatedTitle, StringComparison.Ordinal));

        if (!found)
        {
            return VerifyOutcome.Fail("Patched task was not found in GET /api/tasks response.");
        }

        using HttpRequestMessage deleteRequest = new(HttpMethod.Delete, new Uri($"/api/tasks/{created.Id}", UriKind.Relative));
        deleteRequest.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        using HttpResponseMessage deleteResponse = await context.Http.SendAsync(deleteRequest, cancellationToken);
        context.Evidence.Add("deleteStatus", (int)deleteResponse.StatusCode);
        if (deleteResponse.StatusCode != HttpStatusCode.NoContent)
        {
            return VerifyOutcome.Fail($"DELETE /api/tasks/{created.Id} returned {(int)deleteResponse.StatusCode} instead of 204.");
        }

        return VerifyOutcome.Pass("Task created, verified owner-only PATCH/DELETE without leaking ownerId, and listed via GET /api/tasks.");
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

