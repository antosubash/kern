using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Kern.Tests;

public sealed class PaginationGeneratorTests
{
    [Fact]
    public void MapsPaginatedAndCursorPageToGenericTypeScriptInterfaces()
    {
        const string source = """
            using System.Collections.Generic;
            using Kern.Core.Pagination;
            using Kern.Inertia;

            namespace SampleApp;

            [KernProps]
            public sealed record ItemDto(int Id, string Title);

            [KernProps]
            public sealed record ItemListPageProps(
                Paginated<ItemDto> Items,
                CursorPage<ItemDto>? CursorItems,
                Paginated<IReadOnlyList<ItemDto>> Grouped,
                Paginated<ItemDto?> NullableItems,
                Paginated<Paginated<ItemDto>> Nested);
            """;

        (ImmutableArray<Diagnostic> diagnostics, _, string generatedSource) = SourceGeneratorTests.RunGenerator(source);

        Assert.Empty(diagnostics);
        Dictionary<string, string> interfaces = SourceGeneratorTests.ExtractGeneratedInterfaces(generatedSource);

        const string expectedPage = """
            export interface ItemListPageProps {
              readonly items: Paginated<ItemDto>;
              readonly cursorItems: CursorPage<ItemDto> | null;
              readonly grouped: Paginated<readonly ItemDto[]>;
              readonly nullableItems: Paginated<ItemDto | null>;
              readonly nested: Paginated<Paginated<ItemDto>>;
            }
            """;
        const string expectedPaginated = """
            export interface Paginated<T> {
              readonly items: readonly T[];
              readonly page: number;
              readonly perPage: number;
              readonly total: number;
              readonly totalPages: number;
              readonly hasNext: boolean;
              readonly hasPrevious: boolean;
            }
            """;
        const string expectedCursorPage = """
            export interface CursorPage<T> {
              readonly items: readonly T[];
              readonly perPage: number;
              readonly nextCursor: string | null;
              readonly prevCursor: string | null;
              readonly hasMore: boolean;
            }
            """;

        Assert.Equal(SourceGeneratorTests.NormalizeLineEndings(expectedPage), SourceGeneratorTests.NormalizeLineEndings(interfaces["ItemListPageProps"]));
        Assert.Equal(SourceGeneratorTests.NormalizeLineEndings(expectedPaginated), SourceGeneratorTests.NormalizeLineEndings(interfaces["Paginated"]));
        Assert.Equal(SourceGeneratorTests.NormalizeLineEndings(expectedCursorPage), SourceGeneratorTests.NormalizeLineEndings(interfaces["CursorPage"]));
    }

    [Fact]
    public void DoesNotEmitUnusedPaginationHelperInterfaces()
    {
        const string source = """
            using Kern.Inertia;

            namespace SampleApp;

            [KernProps]
            public sealed record PlainProps(string Title);
            """;

        (ImmutableArray<Diagnostic> diagnostics, _, string generatedSource) = SourceGeneratorTests.RunGenerator(source);

        Assert.Empty(diagnostics);
        Dictionary<string, string> interfaces = SourceGeneratorTests.ExtractGeneratedInterfaces(generatedSource);
        Assert.False(interfaces.ContainsKey("Paginated"));
        Assert.False(interfaces.ContainsKey("CursorPage"));
    }

    [Theory]
    [InlineData("public Paginated<object> Bad { get; set; } = null!;", "Bad", "Paginated<object>")]
    [InlineData("public CursorPage<object> BadCursor { get; set; } = null!;", "BadCursor", "CursorPage<object>")]
    [InlineData("public Paginated<Sometimes<int>> BadNestedSometimes { get; set; } = null!;", "BadNestedSometimes", "Sometimes<int>")]
    public void PaginationWithUnsupportedInnerTypeEmitsKern001(
        string propertyDeclaration,
        string expectedPropertyName,
        string expectedTypeFragment)
    {
        string source = $$"""
            using Kern.Core;
            using Kern.Core.Pagination;
            using Kern.Inertia;

            namespace SampleApp;

            [KernProps]
            public sealed class BrokenPaginationProps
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
        Assert.Contains("BrokenPaginationProps", message, StringComparison.Ordinal);
        Assert.Contains(expectedTypeFragment, message, StringComparison.Ordinal);

        Dictionary<string, string> interfaces = SourceGeneratorTests.ExtractGeneratedInterfaces(generatedSource);
        Assert.False(interfaces.ContainsKey("Paginated"));
        Assert.False(interfaces.ContainsKey("CursorPage"));
        Assert.DoesNotContain("any", SourceGeneratorTests.ExtractGeneratedContent(generatedSource), StringComparison.OrdinalIgnoreCase);
    }
}
