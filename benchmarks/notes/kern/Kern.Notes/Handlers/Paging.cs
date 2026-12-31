using Kern.Notes.Models;

namespace Kern.Notes.Handlers;

internal static class Paging
{
    public const int PerPage = 20;

    public const int MaxPage = 10_000;

    public static int Skip(int page) => (page - 1) * PerPage;

    // Callers fetch PerPage + 1 rows; the extra row only signals that another page exists (no COUNT(*)).
    public static PageResponse<T> ToPage<T>(List<T> rows, int page)
    {
        bool hasMore = rows.Count > PerPage;
        if (hasMore)
        {
            rows.RemoveAt(rows.Count - 1);
        }

        return new PageResponse<T>(rows, page, PerPage, hasMore);
    }
}
