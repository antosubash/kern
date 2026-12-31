using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Kern.Tests;

public sealed class SearchGeneratorTests
{
    [Fact]
    public void MapsPaginatedSearchHitToStrictGenericTypeScriptInterfaces()
    {
        const string source = """
            using System.Collections.Generic;
            using Kern.Core.Pagination;
            using Kern.Core.Search;
            using Kern.Inertia;

            namespace SampleApp;

            [KernProps]
            public sealed record TaskDto(int Id, string Title);

            [KernProps]
            public sealed record SearchPageProps(
                Paginated<SearchHit<TaskDto>>? Results,
                SearchHit<TaskDto> TopHit,
                IReadOnlyList<SearchHeadlineSegment> Segments);
            """;

        (ImmutableArray<Diagnostic> diagnostics, _, string generatedSource) = SourceGeneratorTests.RunGenerator(source);

        Assert.Empty(diagnostics);
        Dictionary<string, string> interfaces = SourceGeneratorTests.ExtractGeneratedInterfaces(generatedSource);

        const string expectedPage = """
            export interface SearchPageProps {
              readonly results: Paginated<SearchHit<TaskDto>> | null;
              readonly topHit: SearchHit<TaskDto>;
              readonly segments: readonly SearchHeadlineSegment[];
            }
            """;
        const string expectedSegment = """
            export interface SearchHeadlineSegment {
              readonly text: string;
              readonly isMatch: boolean;
            }
            """;
        const string expectedSearchHit = """
            export interface SearchHit<T> {
              readonly item: T;
              readonly rank: number;
              readonly headline: readonly SearchHeadlineSegment[];
            }
            """;

        Assert.Equal(SourceGeneratorTests.NormalizeLineEndings(expectedPage), SourceGeneratorTests.NormalizeLineEndings(interfaces["SearchPageProps"]));
        Assert.Equal(SourceGeneratorTests.NormalizeLineEndings(expectedSegment), SourceGeneratorTests.NormalizeLineEndings(interfaces["SearchHeadlineSegment"]));
        Assert.Equal(SourceGeneratorTests.NormalizeLineEndings(expectedSearchHit), SourceGeneratorTests.NormalizeLineEndings(interfaces["SearchHit"]));
        Assert.True(interfaces.ContainsKey("Paginated"));
    }

    [Fact]
    public void DoesNotEmitUnusedSearchHelperInterfaces()
    {
        const string source = """
            using Kern.Inertia;

            namespace SampleApp;

            [KernProps]
            public sealed record PlainSearchlessProps(string Title);
            """;

        (ImmutableArray<Diagnostic> diagnostics, _, string generatedSource) = SourceGeneratorTests.RunGenerator(source);

        Assert.Empty(diagnostics);
        Dictionary<string, string> interfaces = SourceGeneratorTests.ExtractGeneratedInterfaces(generatedSource);
        Assert.False(interfaces.ContainsKey("SearchHit"));
        Assert.False(interfaces.ContainsKey("SearchHeadlineSegment"));
    }

    [Theory]
    [InlineData("public SearchHit<object> BadHit { get; set; } = null!;", "BadHit", "SearchHit<object>")]
    [InlineData("public Paginated<SearchHit<object>> BadPagedHit { get; set; } = null!;", "BadPagedHit", "SearchHit<object>")]
    [InlineData("public Paginated<SearchHit<Sometimes<int>>> BadNestedSometimes { get; set; } = null!;", "BadNestedSometimes", "Sometimes<int>")]
    public void SearchHitWithUnsupportedInnerTypeEmitsKern001(
        string propertyDeclaration,
        string expectedPropertyName,
        string expectedTypeFragment)
    {
        string source = $$"""
            using Kern.Core;
            using Kern.Core.Pagination;
            using Kern.Core.Search;
            using Kern.Inertia;

            namespace SampleApp;

            [KernProps]
            public sealed class BrokenSearchProps
            {
                public string Title { get; set; } = string.Empty;
                {{propertyDeclaration}}
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _, string generatedSource) = SourceGeneratorTests.RunGenerator(source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("KERN001", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        string message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains(expectedPropertyName, message, StringComparison.Ordinal);
        Assert.Contains("BrokenSearchProps", message, StringComparison.Ordinal);
        Assert.Contains(expectedTypeFragment, message, StringComparison.Ordinal);

        Dictionary<string, string> interfaces = SourceGeneratorTests.ExtractGeneratedInterfaces(generatedSource);
        Assert.False(interfaces.ContainsKey("SearchHit"));
        Assert.False(interfaces.ContainsKey("SearchHeadlineSegment"));
        Assert.DoesNotContain("any", SourceGeneratorTests.ExtractGeneratedContent(generatedSource), StringComparison.OrdinalIgnoreCase);
    }
}
