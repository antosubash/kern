using System.Linq.Expressions;
using System.Reflection;
using Kern.Core.Pagination;
using Microsoft.EntityFrameworkCore;

namespace Kern.Data.Pagination;

/// <summary>
/// Offset and keyset/cursor pagination extensions directly over EF Core <see cref="IQueryable{T}"/>
/// with parameterized SQL predicates, deterministic tie-breaking, and no wrapper ORM (Rule 8).
/// </summary>
public static class KernQueryablePaginationExtensions
{
    public static async Task<Paginated<T>> PaginateAsync<T>(
        this IQueryable<T> query,
        int page,
        int perPage,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(perPage, 1);

        long total = await query.LongCountAsync(cancellationToken);
        long offset = (long)(page - 1) * perPage;

        if (total == 0 || offset >= total || offset > int.MaxValue)
        {
            return Paginated.Create<T>([], page, perPage, total);
        }

        List<T> items = await query
            .Skip((int)offset)
            .Take(perPage)
            .ToListAsync(cancellationToken);

        return Paginated.Create(items, page, perPage, total);
    }

    public static Task<Paginated<T>> PaginateAsync<T>(
        this IQueryable<T> query,
        PageQuery pageQuery,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(pageQuery);

        return query.PaginateAsync(pageQuery.Page, pageQuery.PerPage, cancellationToken);
    }

    /// <summary>
    /// Executes keyset/cursor pagination directly against <see cref="IQueryable{T}"/> using a deterministic
    /// <c>(sortSelector, idSelector)</c> ordering and parameterized SQL keyset predicates.
    /// Call <see cref="KernCursorKeyConverter.TryValidateCursor"/> in HTTP handlers to return 400 ProblemDetails
    /// before invoking this method on untrusted user input.
    /// </summary>
    public static async Task<CursorPage<T>> CursorPaginateAsync<T, TSort, TKey>(
        this IQueryable<T> query,
        CursorQuery cursorQuery,
        string sortName,
        Expression<Func<T, TSort>> sortSelector,
        Expression<Func<T, TKey>> idSelector,
        IKernCursorCodec cursorCodec,
        string cursorPurpose,
        CancellationToken cancellationToken = default)
        where TSort : IComparable<TSort>
        where TKey : IComparable<TKey>
    {
        ArgumentNullException.ThrowIfNull(query);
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

        if (decoded is not null)
        {
            if (!KernCursorKeyConverter.TryParse(decoded.Value, out TSort cursorSort) ||
                !KernCursorKeyConverter.TryParse(decoded.Id, out TKey cursorId))
            {
                throw new FormatException("Cursor contains incompatible key values.");
            }

            Expression<Func<T, bool>> predicate = BuildKeysetPredicate(
                sortSelector,
                idSelector,
                cursorSort,
                cursorId,
                effectiveDescending);

            query = query.Where(predicate);
        }

        IOrderedQueryable<T> ordered = effectiveDescending
            ? query.OrderByDescending(sortSelector).ThenByDescending(idSelector)
            : query.OrderBy(sortSelector).ThenBy(idSelector);

        List<T> fetched = await ordered
            .Take(cursorQuery.PerPage + 1)
            .ToListAsync(cancellationToken);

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
            Func<T, TSort> compiledSort = sortSelector.Compile();
            Func<T, TKey> compiledId = idSelector.Compile();
            T first = fetched[0];
            T last = fetched[^1];

            if (isBackward)
            {
                hasMore = true;
                nextCursor = EncodeBoundary(last, sortName, cursorQuery.Direction, isBackward: false, compiledSort, compiledId, cursorCodec, cursorPurpose);
                prevCursor = hasMoreInTravelDirection
                    ? EncodeBoundary(first, sortName, cursorQuery.Direction, isBackward: true, compiledSort, compiledId, cursorCodec, cursorPurpose)
                    : null;
            }
            else
            {
                hasMore = hasMoreInTravelDirection;
                nextCursor = hasMore
                    ? EncodeBoundary(last, sortName, cursorQuery.Direction, isBackward: false, compiledSort, compiledId, cursorCodec, cursorPurpose)
                    : null;
                prevCursor = decoded is not null
                    ? EncodeBoundary(first, sortName, cursorQuery.Direction, isBackward: true, compiledSort, compiledId, cursorCodec, cursorPurpose)
                    : null;
            }
        }
        else
        {
            hasMore = false;
        }

        return CursorPage.Create(fetched, cursorQuery.PerPage, nextCursor, prevCursor, hasMore);
    }

    private static Expression<Func<T, bool>> BuildKeysetPredicate<T, TSort, TKey>(
        Expression<Func<T, TSort>> sortSelector,
        Expression<Func<T, TKey>> idSelector,
        TSort cursorSort,
        TKey cursorId,
        bool descending)
        where TSort : IComparable<TSort>
        where TKey : IComparable<TKey>
    {
        ParameterExpression parameter = Expression.Parameter(typeof(T), "item");
        Expression sortMember = ParameterReplacer.Replace(sortSelector.Parameters[0], parameter, sortSelector.Body);
        Expression idMember = ParameterReplacer.Replace(idSelector.Parameters[0], parameter, idSelector.Body);

        // Wrap values in holder objects so EF Core emits SQL parameters instead of inline literals.
        Expression sortParam = CreateParameterExpression(cursorSort);
        Expression idParam = CreateParameterExpression(cursorId);

        Expression sortPrimary = descending
            ? BuildComparison(sortMember, sortParam, lessThan: true)
            : BuildComparison(sortMember, sortParam, lessThan: false);
        Expression sortEqual = Expression.Equal(sortMember, sortParam);
        Expression idTieBreak = descending
            ? BuildComparison(idMember, idParam, lessThan: true)
            : BuildComparison(idMember, idParam, lessThan: false);

        Expression body = Expression.OrElse(sortPrimary, Expression.AndAlso(sortEqual, idTieBreak));
        return Expression.Lambda<Func<T, bool>>(body, parameter);
    }

    private static BinaryExpression BuildComparison(Expression left, Expression right, bool lessThan)
    {
        Type valueType = left.Type;

        if (valueType == typeof(bool))
        {
            // PostgreSQL defines false < true.
            return lessThan
                ? Expression.AndAlso(Expression.Not(left), right)
                : Expression.AndAlso(left, Expression.Not(right));
        }

        if (valueType == typeof(string))
        {
            MethodInfo compareMethod = typeof(string).GetMethod(
                nameof(string.CompareTo),
                [typeof(string)])!;
            BinaryExpression compared = lessThan
                ? Expression.LessThan(Expression.Call(left, compareMethod, right), Expression.Constant(0))
                : Expression.GreaterThan(Expression.Call(left, compareMethod, right), Expression.Constant(0));
            return compared;
        }

        if (valueType == typeof(Guid))
        {
            MethodInfo compareMethod = typeof(Guid).GetMethod(
                nameof(Guid.CompareTo),
                [typeof(Guid)])!;
            return lessThan
                ? Expression.LessThan(Expression.Call(left, compareMethod, right), Expression.Constant(0))
                : Expression.GreaterThan(Expression.Call(left, compareMethod, right), Expression.Constant(0));
        }

        return lessThan
            ? Expression.LessThan(left, right)
            : Expression.GreaterThan(left, right);
    }

    private static MemberExpression CreateParameterExpression<TValue>(TValue value)
    {
        ParameterBox<TValue> box = new(value);
        return Expression.Property(Expression.Constant(box), nameof(ParameterBox<TValue>.Value));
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

    private sealed class ParameterBox<TValue>(TValue value)
    {
        public TValue Value { get; } = value;
    }

    private sealed class ParameterReplacer(ParameterExpression source, ParameterExpression target) : ExpressionVisitor
    {
        public static Expression Replace(ParameterExpression source, ParameterExpression target, Expression body) =>
            new ParameterReplacer(source, target).Visit(body);

        protected override Expression VisitParameter(ParameterExpression node) =>
            node == source ? target : base.VisitParameter(node);
    }
}
