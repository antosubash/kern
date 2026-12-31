using System.Security.Claims;
using Kern.Core.Notifications;
using Kern.Core.Pagination;
using Kern.Core.UI;
using Kern.Playground.Components.Pages;
using Kern.Playground.Routes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Kern.Playground.Handlers.Notifications;

public static class NotificationsSsrHandler
{
    private static readonly PaginationQueryOptions _paginationOptions = new()
    {
        DefaultPerPage = 10,
        MaxPerPage = 50,
        AllowUnknownQueryParameters = false,
    };

    public static async Task<IResult> Index(
        HttpContext httpContext,
        INotificationStore store,
        CancellationToken cancellationToken)
    {
        string? userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Results.Unauthorized();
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
            unreadOnly: false,
            cancellationToken);
        long unreadCount = await store.GetUnreadCountAsync(userId, cancellationToken);
        IReadOnlyList<NotificationPreference> storedPrefs = await store.GetPreferencesAsync(userId, cancellationToken);
        Dictionary<string, bool> prefMap = storedPrefs.ToDictionary(
            static p => p.Channel,
            static p => p.Enabled,
            StringComparer.Ordinal);

        IReadOnlyList<KeyValuePair<string, bool>> channels = NotificationRoutes.SupportedChannels
            .Select(ch => new KeyValuePair<string, bool>(ch, !prefMap.TryGetValue(ch, out bool enabled) || enabled))
            .ToArray();

        return new RazorComponentResult<NotificationsSsrPage>(
            new
            {
                AppName = "Kern Playground",
                UnreadCount = unreadCount,
                NotificationsPage = page,
                ChannelPreferences = channels,
                UiContext = KernUiContext.FromHttpContext(httpContext),
            });
    }

    public static async Task<IResult> MarkRead(
        Guid id,
        HttpContext httpContext,
        INotificationStore store,
        CancellationToken cancellationToken)
    {
        string? userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Results.Unauthorized();
        }

        _ = await store.MarkAsReadAsync(id, userId, cancellationToken);
        return Results.Redirect("/notifications");
    }

    public static async Task<IResult> MarkAllRead(
        HttpContext httpContext,
        INotificationStore store,
        CancellationToken cancellationToken)
    {
        string? userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Results.Unauthorized();
        }

        _ = await store.MarkAllAsReadAsync(userId, cancellationToken);
        return Results.Redirect("/notifications");
    }

    public static async Task<IResult> UpdatePreference(
        HttpContext httpContext,
        INotificationStore store,
        CancellationToken cancellationToken)
    {
        string? userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Results.Unauthorized();
        }

        if (!httpContext.Request.HasFormContentType)
        {
            return Results.Redirect("/notifications");
        }

        IFormCollection form = await httpContext.Request.ReadFormAsync(cancellationToken);
        string channel = form["channel"].ToString();
        string rawEnabled = form["enabled"].ToString();

        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);
        if (!NotificationRoutes.SupportedChannels.Contains(channel, StringComparer.Ordinal))
        {
            errors["channel"] = [$"Unknown notification channel '{channel}'."];
        }

        if (!bool.TryParse(rawEnabled, out bool enabled))
        {
            errors["enabled"] = ["Field 'enabled' must be 'true' or 'false'."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        _ = await store.SetPreferenceAsync(userId, channel, enabled, cancellationToken);
        return Results.Redirect("/notifications");
    }
}
