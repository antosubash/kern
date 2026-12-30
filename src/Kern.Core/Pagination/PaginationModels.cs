using System.Text.Json.Serialization;

namespace Kern.Core.Pagination;

/// <summary>
/// Sort direction accepted by paginated queries and encoded into keyset cursors.
/// </summary>
public enum SortDirection
{
    Ascending = 0,
    Descending = 1,
}

/// <summary>
/// Factory helpers for creating <see cref="Paginated{T}"/> envelopes with consistent metadata.
/// </summary>
public static class Paginated
{
    /// <summary>
    /// Creates an offset-paginated envelope computing <see cref="Paginated{T}.TotalPages"/>,
    /// <see cref="Paginated{T}.HasNext"/>, and <see cref="Paginated{T}.HasPrevious"/> without integer overflow.
    /// </summary>
    public static Paginated<T> Create<T>(IReadOnlyList<T> items, int page, int perPage, long total)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(perPage, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(total);

        int totalPages = total == 0
            ? 0
            : (int)Math.Min(int.MaxValue, ((total - 1) / perPage) + 1);
        bool hasPrevious = page > 1;
        bool hasNext = page < totalPages;
        return new Paginated<T>(items, page, perPage, total, totalPages, hasNext, hasPrevious);
    }
}

/// <summary>
/// Factory helpers for creating <see cref="CursorPage{T}"/> envelopes.
/// </summary>
public static class CursorPage
{
    public static CursorPage<T> Create<T>(
        IReadOnlyList<T> items,
        int perPage,
        string? nextCursor,
        string? prevCursor,
        bool hasMore) =>
        new(items, perPage, nextCursor, prevCursor, hasMore);
}

/// <summary>
/// Offset-paginated response envelope compatible with <c>[KernProps]</c> TypeScript generation
/// and strict <c>JsonUnmappedMemberHandling.Disallow</c> deserialization.
/// </summary>
/// <typeparam name="T">Item type contained in the page.</typeparam>
public sealed record Paginated<T>
{
    [JsonConstructor]
    public Paginated(
        IReadOnlyList<T> items,
        int page,
        int perPage,
        long total,
        int totalPages,
        bool hasNext,
        bool hasPrevious)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(perPage, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(total);
        ArgumentOutOfRangeException.ThrowIfNegative(totalPages);

        Items = items;
        Page = page;
        PerPage = perPage;
        Total = total;
        TotalPages = totalPages;
        HasNext = hasNext;
        HasPrevious = hasPrevious;
    }

    public IReadOnlyList<T> Items { get; init; }

    public int Page { get; init; }

    public int PerPage { get; init; }

    public long Total { get; init; }

    public int TotalPages { get; init; }

    public bool HasNext { get; init; }

    public bool HasPrevious { get; init; }

    /// <summary>
    /// Projects page items to a new DTO type while preserving all pagination metadata.
    /// </summary>
    public Paginated<TResult> Map<TResult>(Func<T, TResult> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);

        TResult[] mapped = new TResult[Items.Count];
        for (int index = 0; index < Items.Count; index++)
        {
            mapped[index] = selector(Items[index]);
        }

        return new Paginated<TResult>(mapped, Page, PerPage, Total, TotalPages, HasNext, HasPrevious);
    }
}

/// <summary>
/// Keyset/cursor-paginated response envelope compatible with <c>[KernProps]</c> TypeScript generation
/// and strict <c>JsonUnmappedMemberHandling.Disallow</c> deserialization.
/// </summary>
/// <typeparam name="T">Item type contained in the page.</typeparam>
public sealed record CursorPage<T>
{
    [JsonConstructor]
    public CursorPage(
        IReadOnlyList<T> items,
        int perPage,
        string? nextCursor,
        string? prevCursor,
        bool hasMore)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentOutOfRangeException.ThrowIfLessThan(perPage, 1);

        Items = items;
        PerPage = perPage;
        NextCursor = nextCursor;
        PrevCursor = prevCursor;
        HasMore = hasMore;
    }

    public IReadOnlyList<T> Items { get; init; }

    public int PerPage { get; init; }

    public string? NextCursor { get; init; }

    public string? PrevCursor { get; init; }

    public bool HasMore { get; init; }

    /// <summary>
    /// Projects page items to a new DTO type while preserving cursor metadata.
    /// </summary>
    public CursorPage<TResult> Map<TResult>(Func<T, TResult> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);

        TResult[] mapped = new TResult[Items.Count];
        for (int index = 0; index < Items.Count; index++)
        {
            mapped[index] = selector(Items[index]);
        }

        return new CursorPage<TResult>(mapped, PerPage, NextCursor, PrevCursor, HasMore);
    }
}
