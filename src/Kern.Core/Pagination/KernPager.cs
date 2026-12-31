using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.WebUtilities;

namespace Kern.Core.Pagination;

/// <summary>
/// Zero-JavaScript Blazor SSR pagination component built with semantic HTML and Rule 16
/// <c>/vendor/kern-ui/kern-ui.css</c> design tokens. Supports both offset and cursor pagination.
/// </summary>
public sealed class KernPager : ComponentBase
{
    [Parameter]
    public int Page { get; set; } = 1;

    [Parameter]
    public int TotalPages { get; set; } = 1;

    [Parameter]
    public long? Total { get; set; }

    [Parameter]
    public int PerPage { get; set; }

    [Parameter]
    public int ShownCount { get; set; }

    [Parameter]
    public bool HasPrevious { get; set; }

    [Parameter]
    public bool HasNext { get; set; }

    [Parameter]
    public string? PreviousHref { get; set; }

    [Parameter]
    public string? NextHref { get; set; }

    [Parameter]
    public Func<int, string>? PageHref { get; set; }

    [Parameter]
    public string AriaLabel { get; set; } = "Pagination";

    [Parameter]
    public string PreviousLabel { get; set; } = "Previous";

    [Parameter]
    public string NextLabel { get; set; } = "Next";

    [Parameter]
    public bool IsCursor { get; set; }

    [Parameter]
    public int WindowSize { get; set; } = 2;

    /// <summary>
    /// Builds a properly encoded relative href preserving non-null query string parameters.
    /// </summary>
    public static string BuildQueryHref(
        string basePath,
        IEnumerable<KeyValuePair<string, string?>> parameters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(basePath);
        ArgumentNullException.ThrowIfNull(parameters);

        Dictionary<string, string?> filtered = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string?> pair in parameters)
        {
            if (!string.IsNullOrEmpty(pair.Value))
            {
                filtered[pair.Key] = pair.Value;
            }
        }

        return filtered.Count == 0 ? basePath : QueryHelpers.AddQueryString(basePath, filtered);
    }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        bool showNavigation = IsCursor
            ? HasPrevious || HasNext
            : TotalPages > 1 || HasPrevious || HasNext;

        if (!showNavigation && Total is null && ShownCount <= 0)
        {
            return;
        }

        builder.OpenElement(0, "nav");
        builder.AddAttribute(1, "class", "kern-pager");
        builder.AddAttribute(2, "aria-label", string.IsNullOrWhiteSpace(AriaLabel) ? "Pagination" : AriaLabel);

        string summaryText = BuildSummaryText();
        if (!string.IsNullOrEmpty(summaryText))
        {
            builder.OpenElement(3, "p");
            builder.AddAttribute(4, "class", "kern-pager-summary");
            builder.AddAttribute(5, "aria-live", "polite");
            builder.AddContent(6, summaryText);
            builder.CloseElement();
        }

        if (showNavigation)
        {
            builder.OpenElement(7, "ul");
            builder.AddAttribute(8, "class", "kern-pager-list");

            RenderControlItem(builder, PreviousLabel, HasPrevious, PreviousHref, "prev");

            if (!IsCursor && PageHref is not null && TotalPages > 1)
            {
                int effectiveWindow = Math.Max(0, WindowSize);
                IReadOnlyList<int?> tokens = BuildPageTokens(Page, TotalPages, effectiveWindow);
                for (int index = 0; index < tokens.Count; index++)
                {
                    int? token = tokens[index];
                    if (token is null)
                    {
                        builder.OpenElement(20, "li");
                        builder.OpenElement(21, "span");
                        builder.AddAttribute(22, "class", "kern-pager-ellipsis");
                        builder.AddAttribute(23, "aria-hidden", "true");
                        builder.AddContent(24, "\u2026");
                        builder.CloseElement();
                        builder.CloseElement();
                        continue;
                    }

                    int pageNumber = token.Value;
                    string pageText = pageNumber.ToString(CultureInfo.InvariantCulture);
                    bool isCurrent = pageNumber == Page;
                    builder.OpenElement(30, "li");
                    builder.OpenElement(31, "a");
                    builder.AddAttribute(
                        32,
                        "class",
                        isCurrent ? "kern-pager-link kern-pager-current" : "kern-pager-link");
                    builder.AddAttribute(33, "href", PageHref(pageNumber));
                    if (isCurrent)
                    {
                        builder.AddAttribute(34, "aria-current", "page");
                        builder.AddAttribute(
                            35,
                            "aria-label",
                            string.Create(CultureInfo.InvariantCulture, $"Page {pageNumber}, current page"));
                    }
                    else
                    {
                        builder.AddAttribute(
                            36,
                            "aria-label",
                            string.Create(CultureInfo.InvariantCulture, $"Go to page {pageNumber}"));
                    }

                    builder.AddContent(37, pageText);
                    builder.CloseElement();
                    builder.CloseElement();
                }
            }

            RenderControlItem(builder, NextLabel, HasNext, NextHref, "next");

            builder.CloseElement();
        }

        builder.CloseElement();
    }

    private static void RenderControlItem(
        RenderTreeBuilder builder,
        string label,
        bool enabled,
        string? href,
        string rel)
    {
        builder.OpenElement(10, "li");
        if (enabled && !string.IsNullOrEmpty(href))
        {
            builder.OpenElement(11, "a");
            builder.AddAttribute(12, "class", "kern-pager-link kern-pager-control");
            builder.AddAttribute(13, "rel", rel);
            builder.AddAttribute(14, "href", href);
            builder.AddContent(15, label);
            builder.CloseElement();
        }
        else
        {
            builder.OpenElement(16, "span");
            builder.AddAttribute(17, "class", "kern-pager-link kern-pager-control kern-pager-disabled");
            builder.AddAttribute(18, "aria-disabled", "true");
            builder.AddContent(19, label);
            builder.CloseElement();
        }

        builder.CloseElement();
    }

    private string BuildSummaryText()
    {
        if (IsCursor)
        {
            if (ShownCount > 0)
            {
                string noun = ShownCount == 1 ? "item" : "items";
                return string.Create(CultureInfo.InvariantCulture, $"Showing {ShownCount} {noun} (cursor mode)");
            }

            return "No items on this cursor page";
        }

        if (Total is long totalCount)
        {
            if (totalCount == 0)
            {
                return "0 items";
            }

            int safeTotalPages = Math.Max(1, TotalPages);
            int safePage = Math.Clamp(Page, 1, Math.Max(safeTotalPages, Page));
            string noun = totalCount == 1 ? "item" : "items";
            return string.Create(
                CultureInfo.InvariantCulture,
                $"Page {safePage} of {safeTotalPages} · {totalCount} {noun}");
        }

        if (TotalPages > 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"Page {Page} of {TotalPages}");
        }

        return string.Empty;
    }

    internal static IReadOnlyList<int?> BuildPageTokens(int currentPage, int totalPages, int windowSize)
    {
        if (totalPages <= 0)
        {
            return [];
        }

        SortedSet<int> pages = [1, totalPages];
        int start = Math.Max(1, currentPage - windowSize);
        int end = Math.Min(totalPages, currentPage + windowSize);
        for (int page = start; page <= end; page++)
        {
            pages.Add(page);
        }

        List<int?> tokens = new(pages.Count + 2);
        int? previous = null;
        foreach (int page in pages)
        {
            if (previous is int prev && page - prev > 1)
            {
                tokens.Add(page - prev == 2 ? prev + 1 : null);
            }

            tokens.Add(page);
            previous = page;
        }

        return tokens;
    }
}
