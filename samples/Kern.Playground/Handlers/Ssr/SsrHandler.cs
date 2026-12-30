using Kern.Core.Pagination;
using Kern.Core.UI;
using Kern.Playground.Components.Pages;
using Kern.Playground.Models;
using Kern.Playground.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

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

        if (!TaskListRequestParser.TryParse(
            httpContext.Request.Query,
            cursorCodec,
            out ParsedTaskListRequest? parsed,
            out IResult? problemResult) ||
            parsed is null)
        {
            return problemResult!;
        }

        KernUiContext uiContext = KernUiContext.FromHttpContext(httpContext);
        int totalTasks = await repository.CountAsync(cancellationToken);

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
                UiContext = uiContext,
            });
    }
}
