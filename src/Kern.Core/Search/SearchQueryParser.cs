using System.Globalization;
using Kern.Core.Pagination;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Kern.Core.Search;

/// <summary>
/// Factory helpers for creating <see cref="SearchParseResult{TQuery}"/> instances.
/// </summary>
public static class SearchParseResult
{
    public static SearchParseResult<TQuery> Success<TQuery>(TQuery value)
        where TQuery : class
    {
        ArgumentNullException.ThrowIfNull(value);
        return new SearchParseResult<TQuery>(value, new Dictionary<string, string[]>(StringComparer.Ordinal));
    }

    public static SearchParseResult<TQuery> Failure<TQuery>(Dictionary<string, string[]> errors)
        where TQuery : class
    {
        ArgumentNullException.ThrowIfNull(errors);
        return new SearchParseResult<TQuery>(null, errors);
    }
}

/// <summary>
/// Outcome of strict query-string search parsing. Avoids exceptions for expected bad HTTP input.
/// </summary>
public sealed class SearchParseResult<TQuery>
    where TQuery : class
{
    internal SearchParseResult(TQuery? value, Dictionary<string, string[]> errors)
    {
        Value = value;
        Errors = errors;
    }

    public bool IsValid => Errors.Count == 0 && Value is not null;

    public TQuery? Value { get; }

    public IReadOnlyDictionary<string, string[]> Errors { get; }

    /// <summary>
    /// Builds an HTTP 400 <c>ValidationProblemDetails</c> response containing every collected search error.
    /// </summary>
    public IResult ToProblemResult() =>
        TypedResults.ValidationProblem(
            Errors,
            title: "Invalid search query parameters.");
}

/// <summary>
/// Strictly parses full-text search parameters (<c>q</c>, <c>lang</c>/<c>config</c>) and optional pagination parameters
/// from ASP.NET Core <see cref="IQueryCollection"/>. Collects all validation errors at once (Rules 11 &amp; 20).
/// </summary>
public static class SearchQueryParser
{
    private static readonly SearchQueryOptions _defaultOptions = new();

    private static readonly HashSet<string> _searchKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        SearchDefaults.QueryParameter,
        SearchDefaults.LanguageParameter,
        SearchDefaults.ConfigParameter,
    };

    private static readonly HashSet<string> _paginationKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        PaginationDefaults.PageParameter,
        PaginationDefaults.PerPageParameter,
        PaginationDefaults.SortParameter,
        PaginationDefaults.DirectionParameter,
        PaginationDefaults.CursorParameter,
    };

    /// <summary>
    /// Returns <see langword="true"/> when the query contains any canonical search parameter (<c>q</c>, <c>lang</c>, <c>config</c>).
    /// </summary>
    public static bool HasSearchParameters(IQueryCollection query)
    {
        ArgumentNullException.ThrowIfNull(query);

        foreach (string key in query.Keys)
        {
            if (_searchKeys.Contains(key))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Parses only search parameters (<c>q</c> and optional <c>lang</c> or <c>config</c>), rejecting unknown parameters.
    /// </summary>
    public static SearchParseResult<SearchQuery> Parse(
        IQueryCollection query,
        SearchQueryOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        SearchQueryOptions effective = options ?? _defaultOptions;
        effective.Validate();

        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);
        RejectUnknownParameters(query, effective, allowPaginationKeys: false, errors);

        string searchText = ParseQueryText(query, effective, errors);
        string config = ParseConfig(query, effective, errors);

        return errors.Count > 0
            ? SearchParseResult.Failure<SearchQuery>(errors)
            : SearchParseResult.Success(new SearchQuery(searchText, config));
    }

    /// <summary>
    /// Parses full-text search parameters composed with offset pagination parameters (<c>page</c>, <c>perPage</c>, <c>sort</c>, <c>dir</c>).
    /// Collects errors from both search and pagination validation together into one HTTP 400 problem response.
    /// </summary>
    public static SearchParseResult<PagedSearchQuery> ParsePaged(
        IQueryCollection query,
        SearchQueryOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        SearchQueryOptions effective = options ?? _defaultOptions;
        effective.Validate();

        Dictionary<string, string[]> errors = new(StringComparer.Ordinal);
        RejectUnknownParameters(query, effective, allowPaginationKeys: true, errors);

        string searchText = ParseQueryText(query, effective, errors);
        string config = ParseConfig(query, effective, errors);

        PaginationQueryOptions basePagination = effective.Pagination ?? new PaginationQueryOptions
        {
            DefaultSort = SearchDefaults.SortRank,
            DefaultDirection = SortDirection.Descending,
            AllowedSortFields = [SearchDefaults.SortRank],
        };

        // Pass AllowUnknownQueryParameters = true to PaginationQueryParser because this method already
        // validated unknown parameters across the union of search, pagination, and extra allowlists.
        PaginationQueryOptions pageOptions = new()
        {
            DefaultPerPage = basePagination.DefaultPerPage,
            MaxPerPage = basePagination.MaxPerPage,
            MaxPage = basePagination.MaxPage,
            MaxCursorLength = basePagination.MaxCursorLength,
            DefaultSort = basePagination.DefaultSort,
            DefaultDirection = basePagination.DefaultDirection,
            AllowedSortFields = basePagination.AllowedSortFields,
            AllowedExtraParameters = basePagination.AllowedExtraParameters,
            AllowUnknownQueryParameters = true,
        };

        PaginationParseResult<PageQuery> pageResult = PaginationQueryParser.ParsePage(query, pageOptions);
        if (!pageResult.IsValid)
        {
            foreach ((string key, string[] messages) in pageResult.Errors)
            {
                for (int index = 0; index < messages.Length; index++)
                {
                    AddError(errors, key, messages[index]);
                }
            }
        }

        return errors.Count > 0 || pageResult.Value is null
            ? SearchParseResult.Failure<PagedSearchQuery>(errors)
            : SearchParseResult.Success(new PagedSearchQuery(new SearchQuery(searchText, config), pageResult.Value));
    }

    private static void RejectUnknownParameters(
        IQueryCollection query,
        SearchQueryOptions options,
        bool allowPaginationKeys,
        Dictionary<string, string[]> errors)
    {
        if (options.AllowUnknownQueryParameters)
        {
            return;
        }

        HashSet<string>? allowedExtras = options.AllowedExtraParameters.Count > 0
            ? new HashSet<string>(options.AllowedExtraParameters, StringComparer.OrdinalIgnoreCase)
            : null;

        foreach (string key in query.Keys)
        {
            if (_searchKeys.Contains(key))
            {
                continue;
            }

            if (allowPaginationKeys && _paginationKeys.Contains(key))
            {
                continue;
            }

            if (allowedExtras is not null && allowedExtras.Contains(key))
            {
                continue;
            }

            AddError(errors, key, $"Unknown query parameter '{key}'.");
        }
    }

    private static string ParseQueryText(
        IQueryCollection query,
        SearchQueryOptions options,
        Dictionary<string, string[]> errors)
    {
        if (!TryGetSingleValue(query, SearchDefaults.QueryParameter, errors, out string? raw))
        {
            if (options.RequireQuery && !errors.ContainsKey(SearchDefaults.QueryParameter))
            {
                AddError(errors, SearchDefaults.QueryParameter, "Parameter 'q' is required.");
            }

            return string.Empty;
        }

        string value = raw ?? string.Empty;
        if (ContainsControlCharacter(value))
        {
            AddError(errors, SearchDefaults.QueryParameter, "Parameter 'q' must not contain control characters.");
            return string.Empty;
        }

        string trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            if (options.RequireQuery)
            {
                AddError(errors, SearchDefaults.QueryParameter, "Parameter 'q' must not be blank.");
            }

            return string.Empty;
        }

        if (trimmed.Length > options.MaxQueryLength)
        {
            AddError(
                errors,
                SearchDefaults.QueryParameter,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Parameter 'q' exceeds the maximum length of {options.MaxQueryLength} characters."));
            return string.Empty;
        }

        return trimmed;
    }

    private static string ParseConfig(
        IQueryCollection query,
        SearchQueryOptions options,
        Dictionary<string, string[]> errors)
    {
        bool hasLang = TryGetSingleValue(query, SearchDefaults.LanguageParameter, errors, out string? rawLang);
        bool hasConfig = TryGetSingleValue(query, SearchDefaults.ConfigParameter, errors, out string? rawConfig);

        if (hasLang && hasConfig)
        {
            AddError(
                errors,
                SearchDefaults.ConfigParameter,
                "Parameters 'lang' and 'config' cannot be specified together.");
            return options.DefaultConfig;
        }

        if (!hasLang && !hasConfig)
        {
            return options.DefaultConfig;
        }

        string parameterName = hasConfig ? SearchDefaults.ConfigParameter : SearchDefaults.LanguageParameter;
        string raw = (hasConfig ? rawConfig : rawLang) ?? string.Empty;

        if (ContainsControlCharacter(raw))
        {
            AddError(errors, parameterName, $"Parameter '{parameterName}' must not contain control characters.");
            return options.DefaultConfig;
        }

        string trimmed = raw.Trim();
        if (trimmed.Length == 0)
        {
            AddError(errors, parameterName, $"Parameter '{parameterName}' must not be blank.");
            return options.DefaultConfig;
        }

        for (int index = 0; index < options.AllowedConfigs.Count; index++)
        {
            string candidate = options.AllowedConfigs[index];
            if (string.Equals(candidate, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        string allowed = string.Join(", ", options.AllowedConfigs);
        AddError(
            errors,
            parameterName,
            $"Unknown text search configuration '{trimmed}'. Allowed values: {allowed}.");
        return options.DefaultConfig;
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

    private static bool ContainsControlCharacter(string value)
    {
        for (int index = 0; index < value.Length; index++)
        {
            if (char.IsControl(value[index]))
            {
                return true;
            }
        }

        return false;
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
