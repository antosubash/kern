using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Kern.Core.Notifications;
using Kern.Core.Pagination;
using Kern.Data.Notifications.Outbox;
using Kern.Data.Outbox;
using Kern.Playground.Data;
using Kern.Playground.Models;
using Kern.Playground.Notifications;
using Kern.Playground.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Kern.Playground.Routes;

public sealed class UpdateNotificationPreferenceRequest
{
    [Required(ErrorMessage = "Channel is required.")]
    public string Channel { get; set; } = string.Empty;

    public bool Enabled { get; set; }
}

public sealed class AssignTaskRequest
{
    [Required(ErrorMessage = "Assignee user ID is required.")]
    [StringLength(200, MinimumLength = 1, ErrorMessage = "Assignee user ID must be between 1 and 200 characters.")]
    public string AssigneeUserId { get; set; } = string.Empty;
}

public static class NotificationRoutes
{
    public static readonly string[] SupportedChannels =
    [
        KernNotificationDefaults.DatabaseChannel,
        KernNotificationDefaults.MailChannel,
        KernNotificationDefaults.RealtimeChannel,
    ];

    private static readonly PaginationQueryOptions _paginationOptions = new()
    {
        DefaultPerPage = 20,
        MaxPerPage = 100,
        AllowedExtraParameters = ["unreadOnly", "mode"],
        AllowUnknownQueryParameters = false,
    };

    public static void Map(IEndpointRouteBuilder routes)
    {
        ArgumentNullException.ThrowIfNull(routes);

        routes.MapGet(
            "/notifications",
            static async (
                HttpContext httpContext,
                INotificationStore store,
                IKernCursorCodec cursorCodec,
                CancellationToken cancellationToken) =>
            {
                string? userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (string.IsNullOrWhiteSpace(userId))
                {
                    return Results.Unauthorized();
                }

                bool unreadOnly = false;
                if (httpContext.Request.Query.TryGetValue("unreadOnly", out var rawUnread))
                {
                    if (rawUnread.Count != 1 || !bool.TryParse(rawUnread[0], out unreadOnly))
                    {
                        return TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                        {
                            ["unreadOnly"] = ["Parameter 'unreadOnly' must be 'true' or 'false'."],
                        });
                    }
                }

                bool isCursor = false;
                if (httpContext.Request.Query.TryGetValue("mode", out var rawMode))
                {
                    if (rawMode.Count != 1)
                    {
                        return TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                        {
                            ["mode"] = ["Parameter 'mode' must be 'offset' or 'cursor'."],
                        });
                    }

                    if (string.Equals(rawMode[0], "cursor", StringComparison.OrdinalIgnoreCase))
                    {
                        isCursor = true;
                    }
                    else if (!string.Equals(rawMode[0], "offset", StringComparison.OrdinalIgnoreCase))
                    {
                        return TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                        {
                            ["mode"] = ["Parameter 'mode' must be 'offset' or 'cursor'."],
                        });
                    }
                }

                if (isCursor)
                {
                    PaginationParseResult<CursorQuery> cursorResult = PaginationQueryParser.ParseCursor(
                        httpContext.Request.Query,
                        _paginationOptions);
                    if (!cursorResult.IsValid || cursorResult.Value is null)
                    {
                        return cursorResult.ToProblemResult();
                    }

                    try
                    {
                        CursorPage<NotificationRecord> cursorPage = await store.GetCursorPageAsync(
                            userId,
                            cursorResult.Value with { Direction = SortDirection.Descending },
                            cursorCodec,
                            unreadOnly,
                            cancellationToken);
                        return TypedResults.Ok(cursorPage);
                    }
                    catch (FormatException ex)
                    {
                        return TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                        {
                            ["cursor"] = [ex.Message],
                        });
                    }
                }

                PaginationParseResult<PageQuery> pageResult = PaginationQueryParser.ParsePage(
                    httpContext.Request.Query,
                    _paginationOptions);
                if (!pageResult.IsValid || pageResult.Value is null)
                {
                    return pageResult.ToProblemResult();
                }

                Paginated<NotificationRecord> page = await store.GetPageAsync(
                    userId,
                    pageResult.Value.Page,
                    pageResult.Value.PerPage,
                    unreadOnly,
                    cancellationToken);
                return TypedResults.Ok(page);
            })
            .RequireAuthorization()
            .WithName("api.notifications.index");

        routes.MapGet(
            "/notifications/unread-count",
            static async (
                HttpContext httpContext,
                INotificationStore store,
                CancellationToken cancellationToken) =>
            {
                string? userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (string.IsNullOrWhiteSpace(userId))
                {
                    return Results.Unauthorized();
                }

                long unreadCount = await store.GetUnreadCountAsync(userId, cancellationToken);
                return TypedResults.Ok(new { unreadCount });
            })
            .RequireAuthorization()
            .WithName("api.notifications.unreadCount");

        routes.MapPost(
            "/notifications/{id:guid}/read",
            static async (
                Guid id,
                HttpContext httpContext,
                INotificationStore store,
                CancellationToken cancellationToken) =>
            {
                string? userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (string.IsNullOrWhiteSpace(userId))
                {
                    return Results.Unauthorized();
                }

                NotificationRecord? existing = await store.GetByIdAsync(id, userId, cancellationToken);
                if (existing is null)
                {
                    return Results.NotFound();
                }

                bool updated = await store.MarkAsReadAsync(id, userId, cancellationToken);
                return TypedResults.Ok(new { id, read = true, updated });
            })
            .RequireAuthorization()
            .WithName("api.notifications.read");

        routes.MapPost(
            "/notifications/read-all",
            static async (
                HttpContext httpContext,
                INotificationStore store,
                CancellationToken cancellationToken) =>
            {
                string? userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (string.IsNullOrWhiteSpace(userId))
                {
                    return Results.Unauthorized();
                }

                int updated = await store.MarkAllAsReadAsync(userId, cancellationToken);
                return TypedResults.Ok(new { updated });
            })
            .RequireAuthorization()
            .WithName("api.notifications.readAll");

        routes.MapGet(
            "/notifications/preferences",
            static async (
                HttpContext httpContext,
                INotificationStore store,
                CancellationToken cancellationToken) =>
            {
                string? userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (string.IsNullOrWhiteSpace(userId))
                {
                    return Results.Unauthorized();
                }

                IReadOnlyList<NotificationPreference> stored = await store.GetPreferencesAsync(userId, cancellationToken);
                Dictionary<string, bool> enabledByChannel = stored.ToDictionary(
                    static p => p.Channel,
                    static p => p.Enabled,
                    StringComparer.Ordinal);

                var channels = SupportedChannels
                    .Select(channel => new
                    {
                        channel,
                        enabled = !enabledByChannel.TryGetValue(channel, out bool value) || value,
                    })
                    .ToArray();

                return TypedResults.Ok(new { channels });
            })
            .RequireAuthorization()
            .WithName("api.notifications.preferences.index");

        routes.MapPut(
            "/notifications/preferences",
            static async (
                UpdateNotificationPreferenceRequest request,
                HttpContext httpContext,
                INotificationStore store,
                CancellationToken cancellationToken) =>
            {
                string? userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (string.IsNullOrWhiteSpace(userId))
                {
                    return Results.Unauthorized();
                }

                if (!SupportedChannels.Contains(request.Channel, StringComparer.Ordinal))
                {
                    return TypedResults.ValidationProblem(new Dictionary<string, string[]>(StringComparer.Ordinal)
                    {
                        ["channel"] = [$"Unknown notification channel '{request.Channel}'. Allowed: {string.Join(", ", SupportedChannels)}."],
                    });
                }

                NotificationPreference updated = await store.SetPreferenceAsync(
                    userId,
                    request.Channel,
                    request.Enabled,
                    cancellationToken);

                return TypedResults.Ok(new
                {
                    channel = updated.Channel,
                    enabled = updated.Enabled,
                    updatedAt = updated.UpdatedAt,
                });
            })
            .RequireAuthorization()
            .WithName("api.notifications.preferences.update");

        routes.MapPost(
            "/tasks/{id:int}/assign",
            static async (
                int id,
                AssignTaskRequest request,
                HttpContext httpContext,
                ITaskRepository repository,
                IPlaygroundUserStore userStore,
                IKernOutbox outbox,
                KernNotificationOptions notificationOptions,
                KernOutboxRelayService relay,
                TimeProvider timeProvider,
                ILoggerFactory loggerFactory,
                CancellationToken cancellationToken) =>
            {
                string? actorName = httpContext.User.Identity?.Name ?? httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (string.IsNullOrWhiteSpace(actorName))
                {
                    return Results.Unauthorized();
                }

                IReadOnlyList<TaskItem> tasks = await repository.GetAllAsync(cancellationToken);
                TaskItem? task = tasks.FirstOrDefault(item => item.Id == id);
                if (task is null)
                {
                    return Results.NotFound(new { error = "Task not found." });
                }

                PlaygroundUserRecord? assignee = await userStore.FindByIdAsync(request.AssigneeUserId.Trim(), cancellationToken);
                if (assignee is null)
                {
                    return Results.NotFound(new { error = "Assignee user not found." });
                }

                NotificationRecipient recipient = new(assignee.Id, assignee.Email, assignee.Name);
                TaskAssignedNotification notification = new(task.Id, task.Title, actorName);
                string dedupKey = $"task-assigned:{task.Id}:{assignee.Id}:{timeProvider.GetUtcNow().ToUnixTimeMilliseconds()}";

                OutboxEnqueueResult staged;
                PlaygroundDbContext? dbContext = httpContext.RequestServices.GetService(typeof(PlaygroundDbContext)) as PlaygroundDbContext;
                if (dbContext is not null)
                {
                    IExecutionStrategy strategy = dbContext.Database.CreateExecutionStrategy();
                    staged = await strategy.ExecuteAsync(
                        async ct =>
                        {
                            await using IDbContextTransaction tx = await dbContext.Database.BeginTransactionAsync(ct);
                            OutboxEnqueueResult result = await outbox.NotifyAsync(
                                recipient,
                                notification,
                                notificationOptions,
                                timeProvider,
                                tx.GetDbTransaction(),
                                dedupKey: dedupKey,
                                cancellationToken: ct);
                            await tx.CommitAsync(ct);
                            return result;
                        },
                        cancellationToken);
                }
                else
                {
                    InMemoryOutboxStore? inMemoryOutbox = httpContext.RequestServices.GetService(typeof(InMemoryOutboxStore)) as InMemoryOutboxStore;
                    if (inMemoryOutbox is not null)
                    {
                        await using InMemoryOutboxTransaction tx = inMemoryOutbox.BeginTransaction();
                        staged = await outbox.NotifyAsync(
                            recipient,
                            notification,
                            notificationOptions,
                            timeProvider,
                            tx,
                            dedupKey: dedupKey,
                            cancellationToken: cancellationToken);
                        await tx.CommitAsync(cancellationToken);
                    }
                    else
                    {
                        staged = await outbox.NotifyAsync(
                            recipient,
                            notification,
                            notificationOptions,
                            timeProvider,
                            transaction: null,
                            dedupKey: dedupKey,
                            cancellationToken: cancellationToken);
                    }
                }

                await TaskOutboxStaging.BestEffortRelayAsync(
                    relay,
                    loggerFactory.CreateLogger("Kern.Playground.Notifications"),
                    cancellationToken);

                return Results.Accepted(
                    "/api/notifications",
                    new
                    {
                        taskId = task.Id,
                        assigneeUserId = assignee.Id,
                        channels = notification.Channels,
                        outboxId = staged.Id,
                    });
            })
            .RequireAuthorization()
            .WithName("api.tasks.assign");
    }
}
