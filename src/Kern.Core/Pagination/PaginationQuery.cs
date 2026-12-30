using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Kern.Core.Pagination;

/// <summary>
/// Validated offset-pagination query parameters.
/// </summary>
public sealed record PageQuery(int Page, int PerPage, string? Sort, SortDirection Direction);

/// <summary>
/// Validated cursor-pagination query parameters.
/// </summary>
public sealed record CursorQuery(string? Cursor, int PerPage, string? Sort, SortDirection Direction);

/// <summary>
/// Factory helpers for creating <see cref="PaginationParseResult{TQuery}"/> instances.
/// </summary>
public static class PaginationParseResult
{
    public static PaginationParseResult<TQuery> Success<TQuery>(TQuery value)
        where TQuery : class
    {
        ArgumentNullException.ThrowIfNull(value);
        return new PaginationParseResult<TQuery>(value, new Dictionary<string, string[]>(StringComparer.Ordinal));
    }

    public static PaginationParseResult<TQuery> Failure<TQuery>(Dictionary<string, string[]> errors)
        where TQuery : class
    {
        ArgumentNullException.ThrowIfNull(errors);
        return new PaginationParseResult<TQuery>(null, errors);
    }
}

/// <summary>
/// Outcome of strict query-string pagination parsing. Avoids exceptions for expected bad HTTP input.
/// </summary>
public sealed class PaginationParseResult<TQuery>
    where TQuery : class
{
    internal PaginationParseResult(TQuery? value, Dictionary<string, string[]> errors)
    {
        Value = value;
        Errors = errors;
    }

    public bool IsValid => Errors.Count == 0 && Value is not null;

    public TQuery? Value { get; }

    public IReadOnlyDictionary<string, string[]> Errors { get; }

    /// <summary>
    /// Builds an HTTP 400 <c>ValidationProblemDetails</c> response containing every collected query error.
    /// </summary>
    public IResult ToProblemResult() =>
        TypedResults.ValidationProblem(
            Errors,
            title: "Invalid pagination query parameters.");
}

/// <summary>
/// Strictly parses offset and cursor pagination parameters from ASP.NET Core <see cref="IQueryCollection"/>.
/// Collects all validation problems together and rejects unknown, duplicate, conflicting, or oversized inputs.
/// </summary>
public static class PaginationQueryParser
{
    private static readonly PaginationQueryOptions _defaultOptions = new();

    private static readonly HashSet<string> _paginationKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        PaginationDefaults.PageParameter,
        PaginationDefaults.PerPageParameter,
        PaginationDefaults.SortParameter,
        PaginationDefaults.DirectionParameter,
        PaginationDefaults.CursorParameter,
    };

    /// <summary>
    /// Returns <see langword="true"/> when the query contains any canonical pagination parameter.
    /// </summary>
    public static bool HasPaginationParameters(IQueryCollection query)
    {
        ArgumentNullException.ThrowIfNull(query);

        foreach (string key in query.Keys)
        {
            if (_paginationKeys.Contains(key))
            {
                return true;
            }
        }

        return false;
    }

    public static PaginationParseResult<PageQuery> ParsePage(
        IQueryCollection query,
        PaginationQueryOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        PaginationQueryOptions effective = options ?? _defaultOptions;
        effective.Validate();

        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);
        RejectUnknownAndConflictingParameters(query, effective, PaginationDefaults.CursorParameter, errors);

        int page = ParsePositiveInt(
            query,
            PaginationDefaults.PageParameter,
            defaultValue: 1,
            maxValue: effective.MaxPage,
            errors);
        int perPage = ParsePositiveInt(
            query,
            PaginationDefaults.PerPageParameter,
            defaultValue: effective.DefaultPerPage,
            maxValue: effective.MaxPerPage,
            errors);
        string? sort = ParseSort(query, effective, errors);
        SortDirection direction = ParseDirection(query, effective, errors);

        return errors.Count > 0
            ? PaginationParseResult.Failure<PageQuery>(errors)
            : PaginationParseResult.Success(new PageQuery(page, perPage, sort, direction));
    }

    public static PaginationParseResult<CursorQuery> ParseCursor(
        IQueryCollection query,
        PaginationQueryOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        PaginationQueryOptions effective = options ?? _defaultOptions;
        effective.Validate();

        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);
        RejectUnknownAndConflictingParameters(query, effective, PaginationDefaults.PageParameter, errors);

        string? cursor = ParseCursorToken(query, effective, errors);
        int perPage = ParsePositiveInt(
            query,
            PaginationDefaults.PerPageParameter,
            defaultValue: effective.DefaultPerPage,
            maxValue: effective.MaxPerPage,
            errors);
        string? sort = ParseSort(query, effective, errors);
        SortDirection direction = ParseDirection(query, effective, errors);

        return errors.Count > 0
            ? PaginationParseResult.Failure<CursorQuery>(errors)
            : PaginationParseResult.Success(new CursorQuery(cursor, perPage, sort, direction));
    }

    private static void RejectUnknownAndConflictingParameters(
        IQueryCollection query,
        PaginationQueryOptions options,
        string conflictingParameter,
        Dictionary<string, string[]> errors)
    {
        HashSet<string>? allowedExtras = options.AllowedExtraParameters.Count > 0
            ? new HashSet<string>(options.AllowedExtraParameters, StringComparer.OrdinalIgnoreCase)
            : null;

        foreach (string key in query.Keys)
        {
            if (string.Equals(key, conflictingParameter, StringComparison.OrdinalIgnoreCase))
            {
                AddError(
                    errors,
                    key,
                    $"Parameter '{conflictingParameter}' cannot be combined with this pagination mode.");
                continue;
            }

            if (_paginationKeys.Contains(key))
            {
                continue;
            }

            if (!options.AllowUnknownQueryParameters && (allowedExtras is null || !allowedExtras.Contains(key)))
            {
                AddError(errors, key, $"Unknown query parameter '{key}'.");
            }
        }
    }

    private static int ParsePositiveInt(
        IQueryCollection query,
        string key,
        int defaultValue,
        int maxValue,
        Dictionary<string, string[]> errors)
    {
        if (!TryGetSingleValue(query, key, errors, out string? raw))
        {
            return defaultValue;
        }

        if (raw is null)
        {
            return defaultValue;
        }

        if (raw.Length == 0 || string.IsNullOrWhiteSpace(raw))
        {
            AddError(errors, key, $"Parameter '{key}' must be a positive integer.");
            return defaultValue;
        }

        if (!IsAsciiDigits(raw) ||
            !int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) ||
            parsed < 1)
        {
            AddError(errors, key, $"Parameter '{key}' must be a positive integer.");
            return defaultValue;
        }

        if (parsed > maxValue)
        {
            AddError(
                errors,
                key,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Parameter '{key}' must be between 1 and {maxValue}."));
            return defaultValue;
        }

        return parsed;
    }

    private static string? ParseSort(
        IQueryCollection query,
        PaginationQueryOptions options,
        Dictionary<string, string[]> errors)
    {
        if (!TryGetSingleValue(query, PaginationDefaults.SortParameter, errors, out string? raw) || raw is null)
        {
            return options.DefaultSort;
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            AddError(errors, PaginationDefaults.SortParameter, "Parameter 'sort' must not be blank.");
            return options.DefaultSort;
        }

        for (int index = 0; index < options.AllowedSortFields.Count; index++)
        {
            string candidate = options.AllowedSortFields[index];
            if (string.Equals(candidate, raw, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        if (options.AllowedSortFields.Count == 0)
        {
            AddError(errors, PaginationDefaults.SortParameter, "Sorting is not supported on this endpoint.");
        }
        else
        {
            string allowed = string.Join(", ", options.AllowedSortFields);
            AddError(
                errors,
                PaginationDefaults.SortParameter,
                $"Unknown sort field '{raw}'. Allowed values: {allowed}.");
        }

        return options.DefaultSort;
    }

    private static SortDirection ParseDirection(
        IQueryCollection query,
        PaginationQueryOptions options,
        Dictionary<string, string[]> errors)
    {
        if (!TryGetSingleValue(query, PaginationDefaults.DirectionParameter, errors, out string? raw) || raw is null)
        {
            return options.DefaultDirection;
        }

        if (string.Equals(raw, "asc", StringComparison.OrdinalIgnoreCase))
        {
            return SortDirection.Ascending;
        }

        if (string.Equals(raw, "desc", StringComparison.OrdinalIgnoreCase))
        {
            return SortDirection.Descending;
        }

        AddError(
            errors,
            PaginationDefaults.DirectionParameter,
            "Parameter 'dir' must be either 'asc' or 'desc'.");
        return options.DefaultDirection;
    }

    private static string? ParseCursorToken(
        IQueryCollection query,
        PaginationQueryOptions options,
        Dictionary<string, string[]> errors)
    {
        if (!TryGetSingleValue(query, PaginationDefaults.CursorParameter, errors, out string? raw) || raw is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            AddError(errors, PaginationDefaults.CursorParameter, "Parameter 'cursor' must not be blank.");
            return null;
        }

        if (raw.Length > options.MaxCursorLength)
        {
            AddError(
                errors,
                PaginationDefaults.CursorParameter,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Parameter 'cursor' exceeds the maximum length of {options.MaxCursorLength} characters."));
            return null;
        }

        if (!IsBase64Url(raw))
        {
            AddError(errors, PaginationDefaults.CursorParameter, "Parameter 'cursor' contains invalid characters.");
            return null;
        }

        return raw;
    }

    private static bool TryGetSingleValue(
        IQueryCollection query,
        string key,
        Dictionary<string, string[]> errors,
        out string? value)
    {
        if (!query.TryGetValue(key, out StringValues values) || values.Count == 0)
        {
            value = null;
            return false;
        }

        if (values.Count > 1)
        {
            AddError(errors, key, $"Parameter '{key}' must not be specified more than once.");
            value = null;
            return false;
        }

        value = values[0] ?? string.Empty;
        return true;
    }

    private static bool IsAsciiDigits(string value)
    {
        for (int index = 0; index < value.Length; index++)
        {
            if (!char.IsAsciiDigit(value[index]))
            {
                return false;
            }
        }

        return value.Length > 0;
    }

    private static bool IsBase64Url(string value)
    {
        for (int index = 0; index < value.Length; index++)
        {
            char c = value[index];
            bool valid = char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_';
            if (!valid)
            {
                return false;
            }
        }

        return value.Length > 0;
    }

    private static void AddError(Dictionary<string, string[]> errors, string key, string message)
    {
        if (errors.TryGetValue(key, out string[]? existing))
        {
            string[] updated = new string[existing.Length + 1];
            Array.Copy(existing, updated, existing.Length);
            updated[existing.Length] = message;
            errors[key] = updated;
            return;
        }

        errors[key] = [message];
    }
}
