namespace Kern.Core.Pagination;

/// <summary>
/// Shared defaults and safety limits for Kern pagination helpers.
/// </summary>
public static class PaginationDefaults
{
    public const int DefaultPerPage = 20;
    public const int DefaultMaxPerPage = 100;
    public const int DefaultMaxPage = 1_000_000;
    public const int DefaultMaxCursorLength = 2048;
    public const string DefaultCursorPurpose = "Kern.Pagination.Cursor.v1";

    public const string PageParameter = "page";
    public const string PerPageParameter = "perPage";
    public const string SortParameter = "sort";
    public const string DirectionParameter = "dir";
    public const string CursorParameter = "cursor";
}

/// <summary>
/// Strict query-string parsing policy for <see cref="PaginationQueryParser"/>.
/// Unknown query parameters and unlisted sort fields are rejected by default (Rule 11).
/// </summary>
public sealed class PaginationQueryOptions
{
    public int DefaultPerPage { get; init; } = PaginationDefaults.DefaultPerPage;

    public int MaxPerPage { get; init; } = PaginationDefaults.DefaultMaxPerPage;

    public int MaxPage { get; init; } = PaginationDefaults.DefaultMaxPage;

    public int MaxCursorLength { get; init; } = PaginationDefaults.DefaultMaxCursorLength;

    public string? DefaultSort { get; init; }

    public SortDirection DefaultDirection { get; init; } = SortDirection.Ascending;

    /// <summary>
    /// Explicit allowlist of sortable field names. When empty, any supplied <c>sort</c> query parameter is rejected.
    /// </summary>
    public IReadOnlyList<string> AllowedSortFields { get; init; } = [];

    /// <summary>
    /// Explicit allowlist of additional non-pagination query parameter names permitted on the route
    /// (for example <c>mode</c> or <c>status</c>). Ignored when <see cref="AllowUnknownQueryParameters"/> is <see langword="true"/>.
    /// </summary>
    public IReadOnlyList<string> AllowedExtraParameters { get; init; } = [];

    /// <summary>
    /// When <see langword="false"/> (the default), unrecognized query parameters produce a validation error (Rule 11).
    /// </summary>
    public bool AllowUnknownQueryParameters { get; init; }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(DefaultPerPage, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxPerPage, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(DefaultPerPage, MaxPerPage);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxPage, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxCursorLength, 16);
    }
}

/// <summary>
/// Service configuration for <see cref="DataProtectionCursorCodec"/> registered via <c>AddKernPagination</c>.
/// </summary>
public sealed class KernPaginationOptions
{
    /// <summary>
    /// Root ASP.NET Core Data Protection purpose string isolating pagination cursors from other protected payloads.
    /// </summary>
    public string CursorPurpose { get; set; } = PaginationDefaults.DefaultCursorPurpose;

    /// <summary>
    /// Maximum accepted encoded cursor length in characters before decoding is attempted.
    /// </summary>
    public int MaxCursorLength { get; set; } = PaginationDefaults.DefaultMaxCursorLength;
}
