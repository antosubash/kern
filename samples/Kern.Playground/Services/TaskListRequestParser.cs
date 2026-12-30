using Kern.Core.Pagination;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Kern.Playground.Services;

public sealed record ParsedTaskListRequest(
    string Mode,
    PageQuery? PageQuery,
    CursorQuery? CursorQuery,
    string Sort,
    SortDirection Direction,
    int PerPage);

public static class TaskListRequestParser
{
    public const string OffsetMode = "offset";
    public const string CursorMode = "cursor";

    public static bool TryParse(
        IQueryCollection query,
        IKernCursorCodec cursorCodec,
        out ParsedTaskListRequest? request,
        out IResult? problemResult)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(cursorCodec);

        string mode = OffsetMode;
        if (query.TryGetValue("mode", out StringValues modeValues) && modeValues.Count > 0)
        {
            if (modeValues.Count > 1)
            {
                problemResult = TypedResults.ValidationProblem(
                    new Dictionary<string, string[]>(StringComparer.Ordinal)
                    {
                        ["mode"] = ["Parameter 'mode' must not be specified more than once."],
                    },
                    title: "Invalid pagination query parameters.");
                request = null;
                return false;
            }

            string rawMode = modeValues[0] ?? string.Empty;
            if (string.Equals(rawMode, CursorMode, StringComparison.OrdinalIgnoreCase))
            {
                mode = CursorMode;
            }
            else if (string.Equals(rawMode, OffsetMode, StringComparison.OrdinalIgnoreCase))
            {
                mode = OffsetMode;
            }
            else
            {
                problemResult = TypedResults.ValidationProblem(
                    new Dictionary<string, string[]>(StringComparer.Ordinal)
                    {
                        ["mode"] = ["Parameter 'mode' must be either 'offset' or 'cursor'."],
                    },
                    title: "Invalid pagination query parameters.");
                request = null;
                return false;
            }
        }
        else if (query.ContainsKey(PaginationDefaults.CursorParameter))
        {
            mode = CursorMode;
        }

        PaginationQueryOptions options = TaskPagination.CreatePageOptions();
        if (string.Equals(mode, CursorMode, StringComparison.Ordinal))
        {
            PaginationParseResult<CursorQuery> cursorResult = PaginationQueryParser.ParseCursor(query, options);
            if (!cursorResult.IsValid || cursorResult.Value is null)
            {
                problemResult = cursorResult.ToProblemResult();
                request = null;
                return false;
            }

            CursorQuery cursorQuery = cursorResult.Value;
            string sort = TaskPagination.NormalizeSort(cursorQuery.Sort);
            if (!KernCursorKeyConverter.TryValidateCursor(
                cursorCodec,
                cursorQuery.Cursor,
                TaskPagination.CursorPurpose,
                sort,
                cursorQuery.Direction,
                out _,
                out string? cursorError))
            {
                problemResult = TypedResults.ValidationProblem(
                    new Dictionary<string, string[]>(StringComparer.Ordinal)
                    {
                        [PaginationDefaults.CursorParameter] = [cursorError ?? "Cursor is invalid or has been tampered with."],
                    },
                    title: "Invalid pagination query parameters.");
                request = null;
                return false;
            }

            request = new ParsedTaskListRequest(
                CursorMode,
                PageQuery: null,
                cursorQuery with { Sort = sort },
                sort,
                cursorQuery.Direction,
                cursorQuery.PerPage);
            problemResult = null;
            return true;
        }

        PaginationParseResult<PageQuery> pageResult = PaginationQueryParser.ParsePage(query, options);
        if (!pageResult.IsValid || pageResult.Value is null)
        {
            problemResult = pageResult.ToProblemResult();
            request = null;
            return false;
        }

        PageQuery pageQuery = pageResult.Value;
        string normalizedSort = TaskPagination.NormalizeSort(pageQuery.Sort);
        request = new ParsedTaskListRequest(
            OffsetMode,
            pageQuery with { Sort = normalizedSort },
            CursorQuery: null,
            normalizedSort,
            pageQuery.Direction,
            pageQuery.PerPage);
        problemResult = null;
        return true;
    }
}
