using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Serialization;
using Kern.Core.Pagination;

namespace Kern.Core.Search;

/// <summary>
/// Validated full-text search query containing sanitized search text and an allowlisted configuration name.
/// </summary>
public sealed record SearchQuery(string Query, string Config = SearchDefaults.DefaultConfig);

/// <summary>
/// Validated full-text search query composed with offset pagination parameters.
/// </summary>
public sealed record PagedSearchQuery(SearchQuery Search, PageQuery Page);

/// <summary>
/// A safe, structured fragment of a highlighted search headline.
/// Rendering <see cref="Text"/> as plain text (wrapping only <see cref="IsMatch"/> segments in <c>&lt;mark&gt;</c>)
/// eliminates raw HTML injection and XSS across React, Blazor SSR, and JSON APIs (Rule 14).
/// </summary>
public sealed record SearchHeadlineSegment
{
    [JsonConstructor]
    public SearchHeadlineSegment(string text, bool isMatch)
    {
        ArgumentNullException.ThrowIfNull(text);
        Text = text;
        IsMatch = isMatch;
    }

    public string Text { get; init; }

    public bool IsMatch { get; init; }
}

/// <summary>
/// Factory helpers for creating <see cref="SearchHit{T}"/> instances.
/// </summary>
public static class SearchHit
{
    public static SearchHit<T> Create<T>(
        T item,
        double rank,
        IReadOnlyList<SearchHeadlineSegment>? headline = null) =>
        new(item, rank, headline);
}

/// <summary>
/// Ranked full-text search result envelope compatible with <c>[KernProps]</c> TypeScript generation,
/// <see cref="Paginated{T}"/>, and strict <c>JsonUnmappedMemberHandling.Disallow</c> deserialization.
/// </summary>
/// <typeparam name="T">Matched item DTO type.</typeparam>
public sealed record SearchHit<T>
{
    [JsonConstructor]
    public SearchHit(
        T item,
        double rank,
        IReadOnlyList<SearchHeadlineSegment>? headline = null)
    {
        if (double.IsNaN(rank) || double.IsInfinity(rank))
        {
            throw new ArgumentOutOfRangeException(nameof(rank), rank, "Search rank must be a finite number.");
        }

        Item = item;
        Rank = rank;
        Headline = headline ?? [];
    }

    public T Item { get; init; }

    public double Rank { get; init; }

    public IReadOnlyList<SearchHeadlineSegment> Headline { get; init; }

    /// <summary>
    /// Projects the matched item to a new DTO type while preserving rank and safe headline segments.
    /// </summary>
    public SearchHit<TResult> Map<TResult>(Func<T, TResult> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return new SearchHit<TResult>(selector(Item), Rank, Headline);
    }
}

/// <summary>
/// Helpers for building PostgreSQL <c>ts_headline</c> options and parsing output into safe,
/// XSS-proof <see cref="SearchHeadlineSegment"/> lists or HTML-encoded <c>&lt;mark&gt;</c> strings.
/// </summary>
public static class SearchHeadline
{
    public const string DefaultStartDelimiter = "[[[KERN_HL_S]]]";
    public const string DefaultStopDelimiter = "[[[KERN_HL_E]]]";

    /// <summary>
    /// Formats a validated options string for PostgreSQL <c>ts_headline</c>.
    /// Delimiters are rejected if they contain option separators (<c>,</c>, <c>=</c>), quotes, or control characters.
    /// </summary>
    public static string BuildOptionsString(
        SearchHeadlineOptions? options = null,
        string startDelimiter = DefaultStartDelimiter,
        string stopDelimiter = DefaultStopDelimiter)
    {
        SearchHeadlineOptions effective = options ?? new SearchHeadlineOptions();
        effective.Validate();
        ValidateDelimiter(startDelimiter, nameof(startDelimiter));
        ValidateDelimiter(stopDelimiter, nameof(stopDelimiter));

        if (string.Equals(startDelimiter, stopDelimiter, StringComparison.Ordinal))
        {
            throw new ArgumentException("Start and stop headline delimiters must differ.", nameof(stopDelimiter));
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"StartSel={startDelimiter}, StopSel={stopDelimiter}, MaxWords={effective.MaxWords}, MinWords={effective.MinWords}, MaxFragments={effective.MaxFragments}, ShortWord=2, HighlightAll=FALSE");
    }

    /// <summary>
    /// Splits raw headline text marked with <paramref name="startDelimiter"/> and <paramref name="stopDelimiter"/>
    /// into normalized <see cref="SearchHeadlineSegment"/> entries without ever trusting embedded HTML.
    /// Unmatched or nested delimiters are stripped cleanly rather than throwing or emitting raw markup.
    /// </summary>
    public static IReadOnlyList<SearchHeadlineSegment> Parse(
        string? rawHeadline,
        string startDelimiter = DefaultStartDelimiter,
        string stopDelimiter = DefaultStopDelimiter)
    {
        ValidateDelimiter(startDelimiter, nameof(startDelimiter));
        ValidateDelimiter(stopDelimiter, nameof(stopDelimiter));

        if (string.IsNullOrEmpty(rawHeadline))
        {
            return [];
        }

        List<SearchHeadlineSegment> segments = [];
        int cursor = 0;
        bool inMatch = false;

        while (cursor < rawHeadline.Length)
        {
            string marker = inMatch ? stopDelimiter : startDelimiter;
            int markerIndex = rawHeadline.IndexOf(marker, cursor, StringComparison.Ordinal);
            if (markerIndex < 0)
            {
                AppendSegment(segments, rawHeadline[cursor..], inMatch, startDelimiter, stopDelimiter);
                break;
            }

            if (markerIndex > cursor)
            {
                AppendSegment(segments, rawHeadline[cursor..markerIndex], inMatch, startDelimiter, stopDelimiter);
            }

            cursor = markerIndex + marker.Length;
            inMatch = !inMatch;
        }

        return segments;
    }

    /// <summary>
    /// Renders headline segments as HTML where all source text is HTML-encoded and only matched segments
    /// are wrapped in <c>&lt;mark&gt;...&lt;/mark&gt;</c>.
    /// </summary>
    public static string ToSafeHtml(IReadOnlyList<SearchHeadlineSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Count == 0)
        {
            return string.Empty;
        }

        StringBuilder builder = new();
        for (int index = 0; index < segments.Count; index++)
        {
            SearchHeadlineSegment segment = segments[index];
            string encoded = WebUtility.HtmlEncode(segment.Text);
            if (segment.IsMatch)
            {
                builder.Append("<mark>");
                builder.Append(encoded);
                builder.Append("</mark>");
            }
            else
            {
                builder.Append(encoded);
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Concatenates headline segments into plain text with no markup.
    /// </summary>
    public static string ToPlainText(IReadOnlyList<SearchHeadlineSegment> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Count == 0)
        {
            return string.Empty;
        }

        StringBuilder builder = new();
        for (int index = 0; index < segments.Count; index++)
        {
            builder.Append(segments[index].Text);
        }

        return builder.ToString();
    }

    private static void AppendSegment(
        List<SearchHeadlineSegment> segments,
        string rawText,
        bool isMatch,
        string startDelimiter,
        string stopDelimiter)
    {
        // Strip any stray/nested sentinel markers inside text so untrusted input can never spoof match boundaries.
        string sanitized = rawText
            .Replace(startDelimiter, string.Empty, StringComparison.Ordinal)
            .Replace(stopDelimiter, string.Empty, StringComparison.Ordinal);

        if (sanitized.Length == 0)
        {
            return;
        }

        if (segments.Count > 0 && segments[^1].IsMatch == isMatch)
        {
            segments[^1] = new SearchHeadlineSegment(segments[^1].Text + sanitized, isMatch);
            return;
        }

        segments.Add(new SearchHeadlineSegment(sanitized, isMatch));
    }

    private static void ValidateDelimiter(string delimiter, string paramName)
    {
        ArgumentException.ThrowIfNullOrEmpty(delimiter, paramName);

        for (int index = 0; index < delimiter.Length; index++)
        {
            char c = delimiter[index];
            if (c == ',' || c == '=' || c == '"' || c == '\'' || char.IsControl(c))
            {
                throw new ArgumentException(
                    "Headline delimiter must not contain commas, equals signs, quotes, or control characters.",
                    paramName);
            }
        }
    }
}

/// <summary>
/// Reserved driver boundary so an external search engine (such as Meilisearch, Typesense, or Elasticsearch)
/// can replace PostgreSQL full-text search later without changing application handlers (Rule 3).
/// </summary>
/// <typeparam name="TItem">Matched item DTO type.</typeparam>
public interface IKernSearchDriver<TItem>
{
    Task<Paginated<SearchHit<TItem>>> SearchAsync(
        SearchQuery query,
        PageQuery pageQuery,
        CancellationToken cancellationToken = default);
}
