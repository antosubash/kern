using System.Globalization;
using System.Security.Claims;
using Kern.AI;
using Kern.Auth;
using Kern.Jobs;
using Kern.Jobs.Workflows;
using Kern.Mail;
using Kern.Playground.Components.Mail;
using Kern.Playground.Handlers.Auth;
using Kern.Playground.Jobs;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Kern.Playground.Workflows;
using Kern.Realtime;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Hybrid;

namespace Kern.Playground.Routes;

public static class ApiRoutes
{
    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        routes.MapGet("/ping", static () => "pong").WithName("api.ping");
        MapAuthRoutes(routes);
        AuthAccountRoutes.Map(routes);
        StorageRoutes.Map(routes);

        routes.MapGet(
            "/me",
            static (System.Security.Claims.ClaimsPrincipal user) => TypedResults.Ok(new
            {
                id = user.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
                name = user.Identity?.Name,
                roles = user.FindAll(System.Security.Claims.ClaimTypes.Role).Select(static c => c.Value).ToArray(),
            }))
            .RequireAuthorization()
            .WithName("api.me");

        routes.MapGet(
            "/admin/audit",
            static (ITaskAuditLog auditLog) => TypedResults.Ok(new
            {
                entries = auditLog.GetEntries(),
            }))
            .RequireAuthorization(static policy => policy.RequireRole("Admin"))
            .WithName("api.admin.audit");

        routes.MapGet(
            "/tasks",
            static async (ITaskRepository repository, CancellationToken cancellationToken) =>
                TypedResults.Ok(await repository.GetAllAsync(cancellationToken)))
            .WithName("api.tasks.index");

        routes.MapGet(
            "/tasks/stats",
            static async (
                HybridCache cache,
                ITaskRepository repository,
                CancellationToken cancellationToken) =>
                TypedResults.Ok(await TaskStatsCache.GetAsync(cache, repository, cancellationToken)))
            .WithName("api.tasks.stats");

        routes.MapPost(
            "/tasks",
            static async (
                CreateTaskRequest request,
                ITaskRepository repository,
                HybridCache cache,
                IKernQueue queue,
                IKernMailer mailer,
                IKernBroadcaster broadcaster,
                CancellationToken cancellationToken) =>
            {
                TaskItem task = await repository.AddAsync(request.Title, request.Notes, cancellationToken);
                await TaskStatsCache.InvalidateAsync(cache, cancellationToken);
                _ = await queue.DispatchAsync(new AuditTaskCreatedJob(task.Id, task.Title), cancellationToken: cancellationToken);
                string safeTitle = task.Title.Replace('\r', ' ').Replace('\n', ' ');
                _ = await mailer.SendTemplateAsync<TaskCreatedEmail>(
                    new KernMailTemplateMessage
                    {
                        To = [new KernMailAddress("tasks@kern.playground.local", "Playground Team")],
                        Subject = $"New task created: {safeTitle}",
                    },
                    new Dictionary<string, object?>
                    {
                        ["TaskId"] = task.Id,
                        ["TaskTitle"] = task.Title,
                        ["Notes"] = task.Notes,
                    },
                    cancellationToken: cancellationToken);
                await broadcaster.InvalidateAsync("tasks", cancellationToken);
                return TypedResults.Created($"/api/tasks/{task.Id}", task);
            })
            .WithName("api.tasks.store");

        routes.MapPost(
            "/tasks/{id:int}/approval",
            static async (
                int id,
                ITaskRepository repository,
                IKernWorkflowEngine workflows,
                CancellationToken cancellationToken) =>
            {
                IReadOnlyList<TaskItem> tasks = await repository.GetAllAsync(cancellationToken);
                TaskItem? task = tasks.FirstOrDefault(item => item.Id == id);
                if (task is null)
                {
                    return Results.NotFound();
                }

                WorkflowStartResult result = await workflows.StartAsync(
                    new TaskApprovalWorkflow(task.Id, task.Title),
                    new WorkflowStartOptions { DeduplicationKey = $"task-approval:{task.Id}" },
                    cancellationToken);

                return Results.Accepted(
                    $"/api/workflows/{result.RunId}",
                    new { runId = result.RunId, created = result.Created });
            })
            .WithName("api.tasks.approval");

        routes.MapGet(
            "/workflows/{runId:guid}",
            static async (
                Guid runId,
                IKernWorkflowEngine workflows,
                CancellationToken cancellationToken) =>
            {
                WorkflowRunDetails? details = await workflows.GetDetailsAsync(runId, cancellationToken);
                if (details is null)
                {
                    return Results.NotFound();
                }

                // Omit raw step outputJson and token payloadJson so sensitive payloads are never leaked over HTTP.
                return Results.Ok(new
                {
                    run = new
                    {
                        runId = details.Run.RunId,
                        workflowName = details.Run.WorkflowName,
                        queue = details.Run.Queue,
                        status = details.Run.Status.ToString(),
                        version = details.Run.Version,
                        createdAt = details.Run.CreatedAt,
                        updatedAt = details.Run.UpdatedAt,
                        wakeAt = details.Run.WakeAt,
                        completedAt = details.Run.CompletedAt,
                        failureType = details.Run.FailureType,
                        failureMessage = details.Run.FailureMessage,
                    },
                    steps = details.Steps.Select(static step => new
                    {
                        sequence = step.Sequence,
                        stepKey = step.StepKey,
                        stepKind = step.StepKind,
                        completedAt = step.CompletedAt,
                    }),
                    tokens = details.Tokens.Select(static token => new
                    {
                        tokenId = token.TokenId,
                        sequence = token.Sequence,
                        stepKey = token.StepKey,
                        status = token.Status,
                        expiresAt = token.ExpiresAt,
                        createdAt = token.CreatedAt,
                        resolvedAt = token.ResolvedAt,
                    }),
                });
            })
            .WithName("api.workflows.show");

        routes.MapPost(
            "/assistant/runs",
            static async (
                StartAssistantRunRequest request,
                IKernWorkflowEngine workflows,
                CancellationToken cancellationToken) =>
            {
                if (string.IsNullOrWhiteSpace(request.Prompt))
                {
                    return TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                    {
                        ["prompt"] = ["Prompt must not be empty or whitespace."],
                    });
                }

                WorkflowStartResult result = await workflows.StartAsync(
                    new TaskAssistantWorkflow(request.Prompt.Trim()),
                    options: null,
                    cancellationToken);

                return Results.Accepted(
                    $"/api/workflows/{result.RunId}",
                    new { runId = result.RunId, created = result.Created });
            })
            .RequireRateLimiting("assistant-runs")
            .WithName("api.assistant.runs.store");

        routes.MapPost(
            "/assistant/approvals/{tokenId}",
            static async (
                string tokenId,
                AgentApprovalBatchDecision decision,
                IKernWorkflowEngine workflows,
                CancellationToken cancellationToken) =>
            {
                if (decision.Decisions is null || decision.Decisions.Count == 0)
                {
                    return TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                    {
                        ["decisions"] = ["At least one tool approval decision is required."],
                    });
                }

                if (decision.Decisions.Any(static entry => entry is null || string.IsNullOrWhiteSpace(entry.RequestId)))
                {
                    return TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                    {
                        ["decisions"] = ["Each tool approval decision must include a non-empty requestId."],
                    });
                }

                WorkflowTokenResolveResult result = await workflows.ResolveTokenAsync(
                    tokenId,
                    decision,
                    cancellationToken);

                return MapTokenResolveResult(result);
            })
            .WithName("api.assistant.approvals.resolve");

        routes.MapPost(
            "/workflows/tokens/{tokenId}",
            static async (
                string tokenId,
                TaskApprovalDecision decision,
                IKernWorkflowEngine workflows,
                CancellationToken cancellationToken) =>
            {
                WorkflowTokenResolveResult result = await workflows.ResolveTokenAsync(
                    tokenId,
                    decision,
                    cancellationToken);

                return MapTokenResolveResult(result);
            })
            .WithName("api.workflows.tokens.resolve");
    }

    private static IResult MapTokenResolveResult(WorkflowTokenResolveResult result)
    {
        if (result.Resolved)
        {
            return Results.Ok(new { resolved = true, runId = result.RunId });
        }

        if (result.FailureReason?.Contains("not found", StringComparison.OrdinalIgnoreCase) == true)
        {
            return Results.NotFound(new
            {
                resolved = false,
                runId = result.RunId,
                reason = result.FailureReason,
            });
        }

        return Results.Conflict(new
        {
            resolved = false,
            runId = result.RunId,
            reason = result.FailureReason,
        });
    }

    private static void MapAuthRoutes(IEndpointRouteBuilder routes)
    {
        routes.MapPost(
            "/auth/login",
            static async (
                HttpContext httpContext,
                LoginRequest request,
                IPlaygroundUserStore userStore,
                IKernSessionManager sessionManager,
                CancellationToken cancellationToken) =>
            {
                PlaygroundUserRecord? user = await userStore.ValidateCredentialsAsync(
                    request.Email,
                    request.Password,
                    cancellationToken);

                if (user is null)
                {
                    return Results.Json(
                        new { error = "Invalid email or password." },
                        statusCode: StatusCodes.Status401Unauthorized);
                }

                ClaimsPrincipal principal = AuthHandler.CreatePrincipal(user);
                Guid sessionId = await sessionManager.SignInAsync(
                    httpContext,
                    principal,
                    cancellationToken: cancellationToken);

                return Results.Ok(new
                {
                    user = new AuthUserSummary(user.Id, user.Email, user.Name),
                    sessionId = sessionId.ToString("D", CultureInfo.InvariantCulture),
                });
            })
            .RequireRateLimiting("auth-login")
            .WithName("api.auth.login");

        routes.MapPost(
            "/auth/logout",
            static async (
                HttpContext httpContext,
                IKernSessionManager sessionManager,
                CancellationToken cancellationToken) =>
            {
                await sessionManager.SignOutAsync(httpContext, cancellationToken);
                return Results.Ok(new { signedOut = true });
            })
            .WithName("api.auth.logout");

        routes.MapGet(
            "/auth/me",
            static (HttpContext httpContext) =>
            {
                AuthUserSummary? currentUser = AuthHandler.GetCurrentUser(httpContext.User);
                if (currentUser is null)
                {
                    return Results.Unauthorized();
                }

                string sessionId = httpContext.User.FindFirstValue(KernAuthDefaults.SessionIdClaimType) ?? string.Empty;
                return Results.Ok(new { user = currentUser, sessionId });
            })
            .RequireAuthorization()
            .WithName("api.auth.me");

        routes.MapGet(
            "/auth/sessions",
            static async (
                HttpContext httpContext,
                IKernSessionManager sessionManager,
                CancellationToken cancellationToken) =>
            {
                AuthUserSummary? currentUser = AuthHandler.GetCurrentUser(httpContext.User);
                if (currentUser is null)
                {
                    return Results.Unauthorized();
                }

                string currentSessionId = httpContext.User.FindFirstValue(KernAuthDefaults.SessionIdClaimType) ?? string.Empty;
                IReadOnlyList<AuthSessionSummary> activeSessions = await sessionManager.ListActiveSessionsAsync(
                    currentUser.Id,
                    limit: 50,
                    cancellationToken);

                return Results.Ok(new { sessions = AuthHandler.MapSessions(activeSessions, currentSessionId) });
            })
            .RequireAuthorization()
            .WithName("api.auth.sessions.index");

        routes.MapDelete(
            "/auth/sessions/{sessionId:guid}",
            static async (
                Guid sessionId,
                HttpContext httpContext,
                IKernSessionManager sessionManager,
                CancellationToken cancellationToken) =>
            {
                AuthUserSummary? currentUser = AuthHandler.GetCurrentUser(httpContext.User);
                if (currentUser is null)
                {
                    return Results.Unauthorized();
                }

                IReadOnlyList<AuthSessionSummary> ownedSessions = await sessionManager.ListActiveSessionsAsync(
                    currentUser.Id,
                    limit: 100,
                    cancellationToken);

                if (!ownedSessions.Any(session => session.SessionId == sessionId))
                {
                    return Results.NotFound();
                }

                _ = await sessionManager.RevokeSessionAsync(sessionId, cancellationToken);
                return Results.Ok(new
                {
                    revoked = true,
                    sessionId = sessionId.ToString("D", CultureInfo.InvariantCulture),
                });
            })
            .RequireAuthorization()
            .WithName("api.auth.sessions.destroy");

        routes.MapPost(
            "/auth/sessions/revoke-all",
            static async (
                HttpContext httpContext,
                IKernSessionManager sessionManager,
                CancellationToken cancellationToken) =>
            {
                AuthUserSummary? currentUser = AuthHandler.GetCurrentUser(httpContext.User);
                if (currentUser is null)
                {
                    return Results.Unauthorized();
                }

                int revokedCount = await sessionManager.RevokeAllForUserAsync(currentUser.Id, cancellationToken);
                await httpContext.SignOutAsync(KernAuthDefaults.AuthenticationScheme);
                return Results.Ok(new { revokedCount });
            })
            .RequireAuthorization()
            .WithName("api.auth.sessions.revokeAll");

        routes.MapGet(
            "/auth/tokens",
            static async (
                HttpContext httpContext,
                IKernApiTokenManager tokenManager,
                CancellationToken cancellationToken) =>
            {
                AuthUserSummary? currentUser = AuthHandler.GetCurrentUser(httpContext.User);
                if (currentUser is null)
                {
                    return Results.Unauthorized();
                }

                IReadOnlyList<ApiTokenSummary> tokens = await tokenManager.ListActiveTokensAsync(
                    currentUser.Id,
                    limit: 50,
                    cancellationToken);

                return Results.Ok(new
                {
                    tokens = tokens.Select(static token => new
                    {
                        tokenId = token.TokenId.ToString("D", CultureInfo.InvariantCulture),
                        name = token.Name,
                        scopes = token.Scopes,
                        createdAt = token.CreatedAt,
                        lastUsedAt = token.LastUsedAt,
                        expiresAt = token.ExpiresAt,
                    }),
                });
            })
            .RequireAuthorization(static policy => policy.RequireScope("tokens:read"))
            .WithName("api.auth.tokens.index");

        routes.MapPost(
            "/auth/tokens",
            static async (
                CreateApiTokenRequest request,
                HttpContext httpContext,
                IKernApiTokenManager tokenManager,
                CancellationToken cancellationToken) =>
            {
                AuthUserSummary? currentUser = AuthHandler.GetCurrentUser(httpContext.User);
                if (currentUser is null)
                {
                    return Results.Unauthorized();
                }

                if (string.IsNullOrWhiteSpace(request.Name))
                {
                    return TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                    {
                        ["name"] = ["Token name must not be blank."],
                    });
                }

                IReadOnlyList<string> scopes = request.Scopes is { Count: > 0 }
                    ? request.Scopes
                    : ["tasks:read"];

                TimeSpan? lifetime = request.ExpiresInDays is int days
                    ? TimeSpan.FromDays(days)
                    : null;

                IssuedApiToken issued;
                try
                {
                    issued = await tokenManager.CreateTokenAsync(
                        currentUser.Id,
                        request.Name,
                        scopes,
                        lifetime,
                        cancellationToken);
                }
                catch (ArgumentException ex)
                {
                    return TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                    {
                        ["scopes"] = [ex.Message],
                    });
                }

                string tokenId = issued.Token.TokenId.ToString("D", CultureInfo.InvariantCulture);
                return Results.Created(
                    $"/api/auth/tokens/{tokenId}",
                    new
                    {
                        token = new
                        {
                            tokenId,
                            name = issued.Token.Name,
                            scopes = issued.Token.Scopes,
                            createdAt = issued.Token.CreatedAt,
                            expiresAt = issued.Token.ExpiresAt,
                        },
                        plaintextToken = issued.PlaintextToken,
                    });
            })
            .RequireAuthorization(static policy => policy.RequireScope("tokens:write"))
            .WithName("api.auth.tokens.store");

        routes.MapDelete(
            "/auth/tokens/{tokenId:guid}",
            static async (
                Guid tokenId,
                HttpContext httpContext,
                IKernApiTokenManager tokenManager,
                CancellationToken cancellationToken) =>
            {
                AuthUserSummary? currentUser = AuthHandler.GetCurrentUser(httpContext.User);
                if (currentUser is null)
                {
                    return Results.Unauthorized();
                }

                IReadOnlyList<ApiTokenSummary> ownedTokens = await tokenManager.ListActiveTokensAsync(
                    currentUser.Id,
                    limit: 100,
                    cancellationToken);

                if (!ownedTokens.Any(token => token.TokenId == tokenId))
                {
                    return Results.NotFound();
                }

                _ = await tokenManager.RevokeTokenAsync(tokenId, cancellationToken);
                return Results.Ok(new
                {
                    revoked = true,
                    tokenId = tokenId.ToString("D", CultureInfo.InvariantCulture),
                });
            })
            .RequireAuthorization(static policy => policy.RequireScope("tokens:write"))
            .WithName("api.auth.tokens.destroy");

        routes.MapGet(
            "/tokens/verify",
            static (HttpContext httpContext) =>
            {
                string? userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
                string? tokenId = httpContext.User.FindFirstValue(KernAuthDefaults.ApiTokenIdClaimType);
                string[] scopes = [.. httpContext.User
                    .FindAll(KernAuthDefaults.ApiTokenScopeClaimType)
                    .Select(static claim => claim.Value)];

                return Results.Ok(new { userId, tokenId, scopes });
            })
            .RequireAuthorization(static policy => policy.RequireScope("tasks:read"))
            .WithName("api.tokens.verify");
    }
}
