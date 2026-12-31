namespace Kern.Core.Search;

/// <summary>
/// Shared defaults and safety limits for Kern full-text search helpers.
/// </summary>
public static class SearchDefaults
{
    public const string DefaultConfig = "english";
    public const int DefaultMaxQueryLength = 200;
    public const int DefaultHeadlineMaxWords = 24;
    public const int DefaultHeadlineMinWords = 8;
    public const int DefaultHeadlineMaxFragments = 2;

    public const string QueryParameter = "q";
    public const string LanguageParameter = "lang";
    public const string ConfigParameter = "config";
    public const string SortRank = "rank";

    /// <summary>
    /// Built-in PostgreSQL text search configurations accepted by default when no custom allowlist is supplied.
    /// </summary>
    public static IReadOnlyList<string> DefaultAllowedConfigs { get; } =
    [
        "english",
        "simple",
        "german",
        "french",
        "spanish",
        "portuguese",
        "italian",
        "dutch",
        "swedish",
        "norwegian",
        "danish",
        "finnish",
        "russian",
    ];

    /// <summary>
    /// Validates that a PostgreSQL text search configuration identifier contains only lowercase ASCII letters,
    /// digits, and underscores (starting with a letter), up to 63 characters (PostgreSQL NAMEDATALEN - 1).
    /// </summary>
    public static bool IsValidConfigIdentifier(string? config)
    {
        if (string.IsNullOrEmpty(config) || config.Length > 63)
        {
            return false;
        }

        if (!char.IsAsciiLetterLower(config[0]))
        {
            return false;
        }

        for (int index = 1; index < config.Length; index++)
        {
            char c = config[index];
            if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '_')
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Strict query-string parsing policy for <see cref="SearchQueryParser"/>.
/// Unknown query parameters, oversized queries, control characters, and unlisted configurations are rejected (Rules 11 &amp; 20).
/// </summary>
public sealed class SearchQueryOptions
{
    public string DefaultConfig { get; init; } = SearchDefaults.DefaultConfig;

    public IReadOnlyList<string> AllowedConfigs { get; init; } = SearchDefaults.DefaultAllowedConfigs;

    public int MaxQueryLength { get; init; } = SearchDefaults.DefaultMaxQueryLength;

    /// <summary>
    /// When <see langword="true"/> (the default), missing or blank <c>q</c> parameters produce a validation error.
    /// </summary>
    public bool RequireQuery { get; init; } = true;

    /// <summary>
    /// Optional pagination policy used by <see cref="SearchQueryParser.ParsePaged"/>.
    /// When omitted, defaults to <see cref="Pagination.PaginationQueryOptions"/> with <c>AllowedSortFields = ["rank"]</c>.
    /// </summary>
    public Pagination.PaginationQueryOptions? Pagination { get; init; }

    /// <summary>
    /// Explicit allowlist of additional query parameters permitted alongside search parameters.
    /// Ignored when <see cref="AllowUnknownQueryParameters"/> is <see langword="true"/>.
    /// </summary>
    public IReadOnlyList<string> AllowedExtraParameters { get; init; } = [];

    /// <summary>
    /// When <see langword="false"/> (the default), unrecognized query parameters produce a validation error (Rule 11).
    /// </summary>
    public bool AllowUnknownQueryParameters { get; init; }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxQueryLength, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxQueryLength, 1000);
        ArgumentNullException.ThrowIfNull(AllowedConfigs);
        if (AllowedConfigs.Count == 0)
        {
            throw new ArgumentException("AllowedConfigs must contain at least one PostgreSQL text search configuration.", nameof(AllowedConfigs));
        }

        bool defaultAllowed = false;
        for (int index = 0; index < AllowedConfigs.Count; index++)
        {
            string candidate = AllowedConfigs[index];
            if (!SearchDefaults.IsValidConfigIdentifier(candidate))
            {
                throw new ArgumentException(
                    $"Text search configuration '{candidate}' is not a valid lowercase PostgreSQL identifier.",
                    nameof(AllowedConfigs));
            }

            if (string.Equals(candidate, DefaultConfig, StringComparison.Ordinal))
            {
                defaultAllowed = true;
            }
        }

        if (!defaultAllowed)
        {
            throw new ArgumentException(
                $"DefaultConfig '{DefaultConfig}' must be included in AllowedConfigs.",
                nameof(DefaultConfig));
        }

        Pagination?.Validate();
    }
}

/// <summary>
/// Options controlling PostgreSQL <c>ts_headline</c> snippet generation.
/// </summary>
public sealed record SearchHeadlineOptions
{
    public int MaxWords { get; init; } = SearchDefaults.DefaultHeadlineMaxWords;

    public int MinWords { get; init; } = SearchDefaults.DefaultHeadlineMinWords;

    public int MaxFragments { get; init; } = SearchDefaults.DefaultHeadlineMaxFragments;

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MinWords, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxWords, MinWords);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxWords, 200);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxFragments);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxFragments, 10);
    }
}
