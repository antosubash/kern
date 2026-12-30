namespace Kern.Core.Pagination;

/// <summary>
/// Offset and keyset cursor pagination helpers for in-memory collections so fakes and unit tests
/// match EF Core pagination semantics without duplicating math or cursor validation.
/// </summary>
public static class KernEnumerablePaginationExtensions
{
    public static Paginated<T> Paginate<T>(
        this IEnumerable<T> source,
        int page,
        int perPage)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(perPage, 1);

        IReadOnlyList<T> material = source as IReadOnlyList<T> ?? [.. source];
        long total = material.Count;
        long offset = (long)(page - 1) * perPage;

        if (total == 0 || offset >= total || offset > int.MaxValue)
        {
            return Paginated.Create<T>([], page, perPage, total);
        }

        int skip = (int)offset;
        int take = (int)Math.Min(perPage, total - skip);
        T[] items = new T[take];
        for (int index = 0; index < take; index++)
        {
            items[index] = material[skip + index];
        }

        return Paginated.Create(items, page, perPage, total);
    }

    public static Paginated<T> Paginate<T>(
        this IEnumerable<T> source,
        PageQuery pageQuery)
    {
        ArgumentNullException.ThrowIfNull(pageQuery);
        return source.Paginate(pageQuery.Page, pageQuery.PerPage);
    }

    public static CursorPage<T> CursorPaginate<T, TSort, TKey>(
        this IEnumerable<T> source,
        CursorQuery cursorQuery,
        string sortName,
        Func<T, TSort> sortSelector,
        Func<T, TKey> idSelector,
        IKernCursorCodec cursorCodec,
        string cursorPurpose)
        where TSort : IComparable<TSort>
        where TKey : IComparable<TKey>
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(cursorQuery);
        ArgumentException.ThrowIfNullOrWhiteSpace(sortName);
        ArgumentNullException.ThrowIfNull(sortSelector);
        ArgumentNullException.ThrowIfNull(idSelector);
        ArgumentNullException.ThrowIfNull(cursorCodec);
        ArgumentException.ThrowIfNullOrWhiteSpace(cursorPurpose);
        ArgumentOutOfRangeException.ThrowIfLessThan(cursorQuery.PerPage, 1);

        CursorPayload? decoded = null;
        if (cursorQuery.Cursor is not null)
        {
            if (!KernCursorKeyConverter.TryValidateCursor(
                cursorCodec,
                cursorQuery.Cursor,
                cursorPurpose,
                sortName,
                cursorQuery.Direction,
                out decoded,
                out string? error))
            {
                throw new FormatException(error ?? "Cursor is invalid or has been tampered with.");
            }
        }

        bool isBackward = decoded?.IsBackward ?? false;
        bool effectiveDescending = (cursorQuery.Direction == SortDirection.Descending) ^ isBackward;

        IOrderedEnumerable<T> ordered = effectiveDescending
            ? source.OrderByDescending(sortSelector).ThenByDescending(idSelector)
            : source.OrderBy(sortSelector).ThenBy(idSelector);

        IEnumerable<T> filtered = ordered;
        if (decoded is not null)
        {
            if (!KernCursorKeyConverter.TryParse(decoded.Value, out TSort cursorSort) ||
                !KernCursorKeyConverter.TryParse(decoded.Id, out TKey cursorId))
            {
                throw new FormatException("Cursor contains incompatible key values.");
            }

            filtered = ordered.Where(item =>
            {
                int sortComparison = CompareValues(sortSelector(item), cursorSort);
                if (effectiveDescending)
                {
                    if (sortComparison < 0)
                    {
                        return true;
                    }

                    return sortComparison == 0 && CompareValues(idSelector(item), cursorId) < 0;
                }

                if (sortComparison > 0)
                {
                    return true;
                }

                return sortComparison == 0 && CompareValues(idSelector(item), cursorId) > 0;
            });
        }

        List<T> fetched = [.. filtered.Take(cursorQuery.PerPage + 1)];
        bool hasMoreInTravelDirection = fetched.Count > cursorQuery.PerPage;
        if (hasMoreInTravelDirection)
        {
            fetched.RemoveAt(fetched.Count - 1);
        }

        if (isBackward)
        {
            fetched.Reverse();
        }

        string? nextCursor = null;
        string? prevCursor = null;
        bool hasMore;

        if (fetched.Count > 0)
        {
            T first = fetched[0];
            T last = fetched[^1];

            if (isBackward)
            {
                hasMore = true;
                nextCursor = EncodeBoundary(last, sortName, cursorQuery.Direction, isBackward: false, sortSelector, idSelector, cursorCodec, cursorPurpose);
                prevCursor = hasMoreInTravelDirection
                    ? EncodeBoundary(first, sortName, cursorQuery.Direction, isBackward: true, sortSelector, idSelector, cursorCodec, cursorPurpose)
                    : null;
            }
            else
            {
                hasMore = hasMoreInTravelDirection;
                nextCursor = hasMore
                    ? EncodeBoundary(last, sortName, cursorQuery.Direction, isBackward: false, sortSelector, idSelector, cursorCodec, cursorPurpose)
                    : null;
                prevCursor = decoded is not null
                    ? EncodeBoundary(first, sortName, cursorQuery.Direction, isBackward: true, sortSelector, idSelector, cursorCodec, cursorPurpose)
                    : null;
            }
        }
        else
        {
            hasMore = false;
        }

        return CursorPage.Create(fetched, cursorQuery.PerPage, nextCursor, prevCursor, hasMore);
    }

    private static int CompareValues<TValue>(TValue left, TValue right)
        where TValue : IComparable<TValue>
    {
        if (left is string leftString && right is string rightString)
        {
            return string.Compare(leftString, rightString, StringComparison.Ordinal);
        }

        return left.CompareTo(right);
    }

    private static string EncodeBoundary<T, TSort, TKey>(
        T item,
        string sortName,
        SortDirection direction,
        bool isBackward,
        Func<T, TSort> sortSelector,
        Func<T, TKey> idSelector,
        IKernCursorCodec cursorCodec,
        string cursorPurpose) =>
        cursorCodec.Encode(
            new CursorPayload(
                DataProtectionCursorCodec.CurrentVersion,
                sortName,
                direction,
                isBackward,
                KernCursorKeyConverter.Format(sortSelector(item)),
                KernCursorKeyConverter.Format(idSelector(item))),
            cursorPurpose);
}
