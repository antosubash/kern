using System.Text.Json;
using System.Text.Json.Serialization;
using Kern.Core.Pagination;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;

namespace Kern.Tests;

public sealed class PaginationTests
{
    private static readonly JsonSerializerOptions _strictJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private static readonly PaginationQueryOptions _taskOptions = new()
    {
        DefaultPerPage = 10,
        MaxPerPage = 50,
        DefaultSort = "id",
        DefaultDirection = SortDirection.Ascending,
        AllowedSortFields = ["id", "title", "createdAt"],
        AllowedExtraParameters = ["mode"],
    };

    [Fact]
    public void PaginatedAndCursorPage_RoundTripUnderStrictJsonAndComputeMetadata()
    {
        Paginated<string> offset = Paginated.Create(["a", "b"], page: 2, perPage: 2, total: 5);
        Assert.Equal(3, offset.TotalPages);
        Assert.True(offset.HasPrevious);
        Assert.True(offset.HasNext);

        string offsetJson = JsonSerializer.Serialize(offset, _strictJsonOptions);
        Assert.Contains("\"totalPages\":3", offsetJson, StringComparison.Ordinal);
        Assert.Contains("\"hasNext\":true", offsetJson, StringComparison.Ordinal);
        Assert.Contains("\"hasPrevious\":true", offsetJson, StringComparison.Ordinal);

        Paginated<string>? offsetRoundTrip = JsonSerializer.Deserialize<Paginated<string>>(offsetJson, _strictJsonOptions);
        Assert.NotNull(offsetRoundTrip);
        Assert.Equal(offset.Page, offsetRoundTrip.Page);
        Assert.Equal(offset.TotalPages, offsetRoundTrip.TotalPages);
        Assert.Equal(offset.Items, offsetRoundTrip.Items);

        Paginated<int> mapped = offset.Map(static s => s.Length);
        Assert.Equal([1, 1], mapped.Items);
        Assert.Equal(5, mapped.Total);

        Paginated<string> empty = Paginated.Create<string>([], page: 1, perPage: 10, total: 0);
        Assert.Equal(0, empty.TotalPages);
        Assert.False(empty.HasPrevious);
        Assert.False(empty.HasNext);

        CursorPage<string> cursor = CursorPage.Create(["x"], perPage: 1, nextCursor: "nextTok", prevCursor: "prevTok", hasMore: true);
        string cursorJson = JsonSerializer.Serialize(cursor, _strictJsonOptions);
        CursorPage<string>? cursorRoundTrip = JsonSerializer.Deserialize<CursorPage<string>>(cursorJson, _strictJsonOptions);
        Assert.NotNull(cursorRoundTrip);
        Assert.Equal("nextTok", cursorRoundTrip.NextCursor);
        Assert.Equal("prevTok", cursorRoundTrip.PrevCursor);
        Assert.True(cursorRoundTrip.HasMore);
    }

    [Fact]
    public void DataProtectionCursorCodec_EncryptsAndRejectsTamperingOrWrongPurpose()
    {
        ServiceCollection services = new();
        services.AddKernPagination();
        using ServiceProvider provider = services.BuildServiceProvider();
        IKernCursorCodec codec = provider.GetRequiredService<IKernCursorCodec>();

        CursorPayload payload = new(
            DataProtectionCursorCodec.CurrentVersion,
            "createdAt",
            SortDirection.Descending,
            IsBackward: false,
            Value: "2026-12-30T12:00:00.0000000Z",
            Id: "secret-row-42");

        string token = codec.Encode(payload, "endpoint.tasks");
        Assert.DoesNotContain("secret-row-42", token, StringComparison.Ordinal);
        Assert.DoesNotContain("2026-12-30", token, StringComparison.Ordinal);

        Assert.True(codec.TryDecode(token, "endpoint.tasks", out CursorPayload? decoded, out string? error));
        Assert.Null(error);
        Assert.Equal(payload, decoded);

        // Wrong purpose must fail closed.
        Assert.False(codec.TryDecode(token, "endpoint.users", out _, out string? wrongPurposeError));
        Assert.NotNull(wrongPurposeError);
        Assert.DoesNotContain(token, wrongPurposeError, StringComparison.Ordinal);

        // Tampered payload byte must fail closed.
        byte[] raw = WebEncoders.Base64UrlDecode(token);
        raw[^1] ^= 0xFF;
        string tampered = WebEncoders.Base64UrlEncode(raw);
        Assert.False(codec.TryDecode(tampered, "endpoint.tasks", out _, out string? tamperedError));
        Assert.NotNull(tamperedError);
        Assert.DoesNotContain("secret-row-42", tamperedError, StringComparison.Ordinal);

        // Blank, huge, and non-base64url cursors must fail closed.
        Assert.False(codec.TryDecode("   ", "endpoint.tasks", out _, out _));
        Assert.False(codec.TryDecode("not!valid!cursor", "endpoint.tasks", out _, out _));
        Assert.False(codec.TryDecode(new string('A', PaginationDefaults.DefaultMaxCursorLength + 1), "endpoint.tasks", out _, out _));

        // Sort/direction mismatch must fail validation.
        Assert.False(KernCursorKeyConverter.TryValidateCursor(
            codec,
            token,
            "endpoint.tasks",
            expectedSort: "title",
            SortDirection.Descending,
            out _,
            out string? sortMismatch));
        Assert.Contains("sort field", sortMismatch, StringComparison.OrdinalIgnoreCase);

        Assert.False(KernCursorKeyConverter.TryValidateCursor(
            codec,
            token,
            "endpoint.tasks",
            expectedSort: "createdAt",
            SortDirection.Ascending,
            out _,
            out string? dirMismatch));
        Assert.Contains("sort direction", dirMismatch, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("page", "0")]
    [InlineData("page", "-1")]
    [InlineData("page", "1.5")]
    [InlineData("page", "abc")]
    [InlineData("page", "")]
    [InlineData("page", " ")]
    [InlineData("page", "+1")]
    [InlineData("page", "1000001")]
    [InlineData("perPage", "0")]
    [InlineData("perPage", "-5")]
    [InlineData("perPage", "51")]
    [InlineData("perPage", "999")]
    [InlineData("perPage", "abc")]
    [InlineData("perPage", "")]
    [InlineData("sort", "")]
    [InlineData("sort", "password")]
    [InlineData("sort", "id; DROP TABLE tasks")]
    [InlineData("dir", "")]
    [InlineData("dir", "up")]
    [InlineData("dir", "ascending")]
    [InlineData("unknown", "1")]
    public void ParsePage_RejectsBadInputs(string key, string value)
    {
        QueryCollection query = new(new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            [key] = value,
        });

        PaginationParseResult<PageQuery> result = PaginationQueryParser.ParsePage(query, _taskOptions);
        Assert.False(result.IsValid);
        Assert.Contains(key, result.Errors.Keys);
    }

    [Fact]
    public void ParsePage_RejectsDuplicateConflictingAndMultipleErrorsAtOnce()
    {
        QueryCollection duplicate = new(new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["page"] = new(["1", "2"]),
        });
        PaginationParseResult<PageQuery> dupResult = PaginationQueryParser.ParsePage(duplicate, _taskOptions);
        Assert.False(dupResult.IsValid);
        Assert.Contains("page", dupResult.Errors.Keys);

        QueryCollection multi = new(new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["page"] = "-2",
            ["perPage"] = "500",
            ["sort"] = "nonexistent",
            ["dir"] = "sideways",
            ["cursor"] = "abc",
            ["extra"] = "unexpected",
        });
        PaginationParseResult<PageQuery> multiResult = PaginationQueryParser.ParsePage(multi, _taskOptions);
        Assert.False(multiResult.IsValid);
        Assert.Contains("page", multiResult.Errors.Keys);
        Assert.Contains("perPage", multiResult.Errors.Keys);
        Assert.Contains("sort", multiResult.Errors.Keys);
        Assert.Contains("dir", multiResult.Errors.Keys);
        Assert.Contains("cursor", multiResult.Errors.Keys);
        Assert.Contains("extra", multiResult.Errors.Keys);
    }

    [Fact]
    public void ParseCursor_RejectsBlankHugeInvalidCharsAndPageConflict()
    {
        QueryCollection bad = new(new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["cursor"] = "   ",
            ["page"] = "2",
        });
        PaginationParseResult<CursorQuery> result = PaginationQueryParser.ParseCursor(bad, _taskOptions);
        Assert.False(result.IsValid);
        Assert.Contains("cursor", result.Errors.Keys);
        Assert.Contains("page", result.Errors.Keys);

        QueryCollection huge = new(new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["cursor"] = new string('a', PaginationDefaults.DefaultMaxCursorLength + 5),
        });
        Assert.False(PaginationQueryParser.ParseCursor(huge, _taskOptions).IsValid);

        QueryCollection badChars = new(new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["cursor"] = "abc+def/ghi=",
        });
        Assert.False(PaginationQueryParser.ParseCursor(badChars, _taskOptions).IsValid);

        // Sort rejected when allowlist is empty.
        QueryCollection sortNotAllowed = new(new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["sort"] = "id",
        });
        Assert.False(PaginationQueryParser.ParseCursor(sortNotAllowed, new PaginationQueryOptions()).IsValid);
    }

    [Fact]
    public async Task KernPager_RendersAccessibleZeroJsOffsetAndCursorMarkup()
    {
        ServiceCollection services = new();
        using ServiceProvider serviceProvider = services.BuildServiceProvider();
        await using HtmlRenderer renderer = new(serviceProvider, NullLoggerFactory.Instance);

        string offsetHtml = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            ParameterView parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(KernPager.Page)] = 5,
                [nameof(KernPager.TotalPages)] = 10,
                [nameof(KernPager.Total)] = 95L,
                [nameof(KernPager.PerPage)] = 10,
                [nameof(KernPager.ShownCount)] = 10,
                [nameof(KernPager.HasPrevious)] = true,
                [nameof(KernPager.HasNext)] = true,
                [nameof(KernPager.PreviousHref)] = "/items?page=4",
                [nameof(KernPager.NextHref)] = "/items?page=6",
                [nameof(KernPager.PageHref)] = (Func<int, string>)(p => $"/items?page={p}"),
            });
            HtmlRootComponent root = await renderer.RenderComponentAsync<KernPager>(parameters);
            return root.ToHtmlString();
        });

        Assert.Contains("aria-label=\"Pagination\"", offsetHtml, StringComparison.Ordinal);
        Assert.Contains("aria-current=\"page\"", offsetHtml, StringComparison.Ordinal);
        Assert.Contains("Page 5 of 10 &#xB7; 95 items", offsetHtml, StringComparison.Ordinal);
        Assert.Contains("href=\"/items?page=4\"", offsetHtml, StringComparison.Ordinal);
        Assert.Contains("href=\"/items?page=6\"", offsetHtml, StringComparison.Ordinal);
        Assert.Contains("kern-pager-ellipsis", offsetHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", offsetHtml, StringComparison.OrdinalIgnoreCase);

        string cursorHtml = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            ParameterView parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(KernPager.IsCursor)] = true,
                [nameof(KernPager.ShownCount)] = 2,
                [nameof(KernPager.HasPrevious)] = false,
                [nameof(KernPager.HasNext)] = true,
                [nameof(KernPager.NextHref)] = "/items?cursor=abc",
            });
            HtmlRootComponent root = await renderer.RenderComponentAsync<KernPager>(parameters);
            return root.ToHtmlString();
        });

        Assert.Contains("aria-disabled=\"true\"", cursorHtml, StringComparison.Ordinal);
        Assert.Contains("href=\"/items?cursor=abc\"", cursorHtml, StringComparison.Ordinal);
        Assert.Contains("Showing 2 items (cursor mode)", cursorHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", cursorHtml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void KernPager_BuildQueryHref_EncodesValuesAndSkipsEmptyParameters()
    {
        string href = KernPager.BuildQueryHref(
            "/ssr",
            [
                new("mode", "cursor"),
                new("cursor", "abc_123-xyz"),
                new("empty", null),
                new("blank", string.Empty),
            ]);

        Assert.Equal("/ssr?mode=cursor&cursor=abc_123-xyz", href);
    }
}
