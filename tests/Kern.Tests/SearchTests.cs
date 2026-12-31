using System.Text.Json;
using System.Text.Json.Serialization;
using Kern.Core.Pagination;
using Kern.Core.Search;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Kern.Tests;

public sealed class SearchTests
{
    private static readonly JsonSerializerOptions _strictJsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    [Fact]
    public void ParsePaged_ValidQueryWithConfigAndPagination_Succeeds()
    {
        QueryCollection query = new(new Dictionary<string, StringValues>(StringComparer.Ordinal)
        {
            ["q"] = "  \"postgres search\" OR gin -legacy  ",
            ["lang"] = "English",
            ["page"] = "2",
            ["perPage"] = "15",
            ["sort"] = "rank",
            ["dir"] = "desc",
        });

        SearchParseResult<PagedSearchQuery> result = SearchQueryParser.ParsePaged(query);

        Assert.True(result.IsValid);
        Assert.NotNull(result.Value);
        Assert.Equal("\"postgres search\" OR gin -legacy", result.Value.Search.Query);
        Assert.Equal("english", result.Value.Search.Config);
        Assert.Equal(2, result.Value.Page.Page);
        Assert.Equal(15, result.Value.Page.PerPage);
        Assert.Equal("rank", result.Value.Page.Sort);
        Assert.Equal(SortDirection.Descending, result.Value.Page.Direction);
    }

    [Fact]
    public void Parse_RejectsMissingBlankTooLongControlCharsUnknownConfigAndUnknownParams()
    {
        SearchParseResult<SearchQuery> missing = SearchQueryParser.Parse(new QueryCollection());
        Assert.False(missing.IsValid);
        Assert.True(missing.Errors.ContainsKey("q"));

        SearchParseResult<SearchQuery> blank = SearchQueryParser.Parse(MakeQuery(("q", "   ")));
        Assert.False(blank.IsValid);
        Assert.True(blank.Errors.ContainsKey("q"));

        SearchParseResult<SearchQuery> tooLong = SearchQueryParser.Parse(MakeQuery(("q", new string('a', 201))));
        Assert.False(tooLong.IsValid);
        Assert.True(tooLong.Errors.ContainsKey("q"));

        SearchParseResult<SearchQuery> controlChar = SearchQueryParser.Parse(MakeQuery(("q", "hello\0world")));
        Assert.False(controlChar.IsValid);
        Assert.True(controlChar.Errors.ContainsKey("q"));

        SearchParseResult<SearchQuery> newlineChar = SearchQueryParser.Parse(MakeQuery(("q", "hello\nworld")));
        Assert.False(newlineChar.IsValid);
        Assert.True(newlineChar.Errors.ContainsKey("q"));

        SearchParseResult<SearchQuery> unknownConfig = SearchQueryParser.Parse(MakeQuery(("q", "task"), ("lang", "english; DROP TABLE Tasks;")));
        Assert.False(unknownConfig.IsValid);
        Assert.True(unknownConfig.Errors.ContainsKey("lang"));

        SearchParseResult<SearchQuery> conflictingConfig = SearchQueryParser.Parse(MakeQuery(("q", "task"), ("lang", "english"), ("config", "simple")));
        Assert.False(conflictingConfig.IsValid);
        Assert.True(conflictingConfig.Errors.ContainsKey("config"));

        SearchParseResult<SearchQuery> unknownParam = SearchQueryParser.Parse(MakeQuery(("q", "task"), ("extra", "nope")));
        Assert.False(unknownParam.IsValid);
        Assert.True(unknownParam.Errors.ContainsKey("extra"));

        SearchParseResult<SearchQuery> duplicate = SearchQueryParser.Parse(new QueryCollection(
            new Dictionary<string, StringValues>(StringComparer.Ordinal)
            {
                ["q"] = new(["one", "two"]),
            }));
        Assert.False(duplicate.IsValid);
        Assert.True(duplicate.Errors.ContainsKey("q"));
    }

    [Fact]
    public void ParsePaged_CollectsSearchAndPaginationErrorsTogether()
    {
        SearchParseResult<PagedSearchQuery> result = SearchQueryParser.ParsePaged(
            MakeQuery(("q", " "), ("config", "klingon"), ("page", "0"), ("sort", "secret"), ("bogus", "1")));

        Assert.False(result.IsValid);
        Assert.True(result.Errors.ContainsKey("q"));
        Assert.True(result.Errors.ContainsKey("config"));
        Assert.True(result.Errors.ContainsKey("page"));
        Assert.True(result.Errors.ContainsKey("sort"));
        Assert.True(result.Errors.ContainsKey("bogus"));
    }

    [Fact]
    public void SearchQueryOptions_RejectsInvalidConfigIdentifier()
    {
        SearchQueryOptions options = new()
        {
            DefaultConfig = "bad;config",
            AllowedConfigs = ["bad;config"],
        };

        Assert.Throws<ArgumentException>(() => SearchQueryParser.Parse(MakeQuery(("q", "task")), options));
    }

    [Fact]
    public void SearchHeadline_ParseAndToSafeHtml_EscapesXssAndStripsForgedDelimiters()
    {
        string start = SearchHeadline.DefaultStartDelimiter;
        string stop = SearchHeadline.DefaultStopDelimiter;
        string raw = $"{start}Search{stop} <script>alert(1)</script> {start}forged{start}{stop}";

        IReadOnlyList<SearchHeadlineSegment> segments = SearchHeadline.Parse(raw);
        Assert.Equal(3, segments.Count);
        Assert.Equal(new SearchHeadlineSegment("Search", true), segments[0]);
        Assert.Equal(new SearchHeadlineSegment(" <script>alert(1)</script> ", false), segments[1]);
        Assert.Equal(new SearchHeadlineSegment("forged", true), segments[2]);

        string safeHtml = SearchHeadline.ToSafeHtml(segments);
        Assert.Equal("<mark>Search</mark> &lt;script&gt;alert(1)&lt;/script&gt; <mark>forged</mark>", safeHtml);
        Assert.DoesNotContain("<script>", safeHtml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(start, safeHtml, StringComparison.Ordinal);
        Assert.DoesNotContain(stop, safeHtml, StringComparison.Ordinal);
    }

    [Fact]
    public void SearchHit_RoundTripsUnderStrictDisallowUnmappedMembers()
    {
        SearchHit<string> original = SearchHit.Create(
            "Sample",
            0.42,
            [new SearchHeadlineSegment("Sam", true), new SearchHeadlineSegment("ple", false)]);

        string json = JsonSerializer.Serialize(original, _strictJsonOptions);
        SearchHit<string>? deserialized = JsonSerializer.Deserialize<SearchHit<string>>(json, _strictJsonOptions);

        Assert.NotNull(deserialized);
        Assert.Equal(original.Item, deserialized.Item);
        Assert.Equal(original.Rank, deserialized.Rank);
        Assert.Equal(original.Headline, deserialized.Headline);

        Assert.Throws<JsonException>(() =>
            JsonSerializer.Deserialize<SearchHit<string>>(
                """{"item":"Sample","rank":0.4,"headline":[],"unexpected":true}""",
                _strictJsonOptions));
    }

    [Fact]
    public void InMemorySearch_SupportsPhraseOrNegationRankingAndHeadlines()
    {
        (int Id, string Text)[] rows =
        [
            (1, "Postgres full text search ranking with Postgres GIN index"),
            (2, "Postgres legacy trigger search"),
            (3, "Blazor SSR overview with zero JavaScript"),
            (4, "Exact phrase search demo"),
        ];

        Paginated<SearchHit<(int Id, string Text)>> ranked = rows.SearchInMemory(
            static r => r.Text,
            static r => r.Id,
            new SearchQuery("postgres -legacy"),
            new PageQuery(1, 10, "rank", SortDirection.Descending));

        SearchHit<(int Id, string Text)> single = Assert.Single(ranked.Items);
        Assert.Equal(1, single.Item.Id);
        Assert.Contains(single.Headline, static s => s.IsMatch && s.Text.Equals("Postgres", StringComparison.OrdinalIgnoreCase));

        Paginated<SearchHit<(int Id, string Text)>> phrase = rows.SearchInMemory(
            static r => r.Text,
            static r => r.Id,
            new SearchQuery("\"exact phrase\""),
            new PageQuery(1, 10, "rank", SortDirection.Descending));

        Assert.Equal(4, Assert.Single(phrase.Items).Item.Id);

        Paginated<SearchHit<(int Id, string Text)>> orQuery = rows.SearchInMemory(
            static r => r.Text,
            static r => r.Id,
            new SearchQuery("blazor OR phrase"),
            new PageQuery(1, 10, "rank", SortDirection.Descending));

        Assert.Equal(2, orQuery.Total);
    }

    private static QueryCollection MakeQuery(params (string Key, string Value)[] pairs)
    {
        Dictionary<string, StringValues> dict = new(StringComparer.Ordinal);
        foreach ((string key, string value) in pairs)
        {
            dict[key] = value;
        }

        return new QueryCollection(dict);
    }
}
