using System.Security.Claims;
using Kern.Core.Notifications;
using Kern.Core.Pagination;
using Kern.Core.Search;
using Kern.Core.UI;
using Kern.Playground.Components.Pages;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Playground.Handlers.Ssr;

public static class SsrHandler
{
    public static async Task<IResult> Show(
        HttpContext httpContext,
        ITaskRepository repository,
        IKernCursorCodec cursorCodec,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(cursorCodec);

        KernUiContext uiContext = KernUiContext.FromHttpContext(httpContext);
        IReadOnlyList<KernFlashMessage> flashMessages = httpContext.RequestServices.GetService<IKernFlash>()?.Consume() ?? [];
        int totalTasks = await repository.CountAsync(cancellationToken);
        long unreadNotifications = 0;
        string? userId = httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!string.IsNullOrWhiteSpace(userId))
        {
            INotificationStore? notificationStore = httpContext.RequestServices.GetService<INotificationStore>();
            if (notificationStore is not null)
            {
                unreadNotifications = await notificationStore.GetUnreadCountAsync(userId, cancellationToken);
            }
        }

        if (SearchQueryParser.HasSearchParameters(httpContext.Request.Query))
        {
            SearchParseResult<PagedSearchQuery> searchParsed = SearchQueryParser.ParsePaged(
                httpContext.Request.Query,
                TaskSearch.CreateSearchOptions());
            if (!searchParsed.IsValid || searchParsed.Value is null)
            {
                return searchParsed.ToProblemResult();
            }

            Paginated<SearchHit<TaskItem>> searchResults = await repository.SearchAsync(
                searchParsed.Value.Search,
                searchParsed.Value.Page,
                cancellationToken);

            return new RazorComponentResult<SsrHomePage>(
                new
                {
                    AppName = "Kern Playground",
                    Mode = TaskListRequestParser.OffsetMode,
                    Sort = searchParsed.Value.Page.Sort ?? SearchDefaults.SortRank,
                    Direction = TaskPagination.DirectionToken(searchParsed.Value.Page.Direction),
                    PerPage = searchParsed.Value.Page.PerPage,
                    TotalTasks = totalTasks,
                    TasksPage = (Paginated<TaskItem>?)null,
                    CursorPage = (CursorPage<TaskItem>?)null,
                    SearchQuery = searchParsed.Value.Search.Query,
                    SearchConfig = searchParsed.Value.Search.Config,
                    SearchResults = searchResults,
                    UiContext = uiContext,
                    UnreadNotifications = unreadNotifications,
                    FlashMessages = flashMessages,
                });
        }

        if (!TaskListRequestParser.TryParse(
            httpContext.Request.Query,
            cursorCodec,
            out ParsedTaskListRequest? parsed,
            out IResult? problemResult) ||
            parsed is null)
        {
            return problemResult!;
        }

        Paginated<TaskItem>? offsetPage = null;
        CursorPage<TaskItem>? cursorPage = null;

        if (string.Equals(parsed.Mode, TaskListRequestParser.CursorMode, StringComparison.Ordinal) &&
            parsed.CursorQuery is not null)
        {
            cursorPage = await repository.GetCursorPageAsync(parsed.CursorQuery, cursorCodec, cancellationToken);
        }
        else if (parsed.PageQuery is not null)
        {
            offsetPage = await repository.GetPageAsync(parsed.PageQuery, cancellationToken);
        }

        return new RazorComponentResult<SsrHomePage>(
            new
            {
                AppName = "Kern Playground",
                Mode = parsed.Mode,
                Sort = parsed.Sort,
                Direction = TaskPagination.DirectionToken(parsed.Direction),
                PerPage = parsed.PerPage,
                TotalTasks = totalTasks,
                TasksPage = offsetPage,
                CursorPage = cursorPage,
                SearchQuery = (string?)null,
                SearchConfig = SearchDefaults.DefaultConfig,
                SearchResults = (Paginated<SearchHit<TaskItem>>?)null,
                UiContext = uiContext,
                UnreadNotifications = unreadNotifications,
                FlashMessages = flashMessages,
            });
    }
}
