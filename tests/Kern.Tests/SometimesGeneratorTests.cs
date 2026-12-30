using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Kern.Tests;

public sealed class SometimesGeneratorTests
{
    [Fact]
    public void MapsSometimesPropertiesToOptionalTypeScriptFields()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Text.Json.Serialization;
            using Kern.Core;
            using Kern.Inertia;

            namespace SampleApp;

            [KernProps]
            public sealed class ChildPatchProps
            {
                public string Label { get; set; } = string.Empty;
            }

            [KernProps]
            public sealed class TaskPatchProps
            {
                public Sometimes<string> Title { get; set; }
                public Sometimes<string?> Notes { get; set; }
                public Sometimes<bool> Done { get; set; }
                public Sometimes<int?> Priority { get; set; }
                public Sometimes<IReadOnlyList<string>> Tags { get; set; }
                public Sometimes<ChildPatchProps?> Child { get; set; }

                [JsonPropertyName("due_date")]
                public Sometimes<string> DueDate { get; set; }

                public string RequiredField { get; set; } = string.Empty;
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _, string generatedSource) = SourceGeneratorTests.RunGenerator(source);

        Assert.Empty(diagnostics);
        Dictionary<string, string> interfaces = SourceGeneratorTests.ExtractGeneratedInterfaces(generatedSource);
        string rendered = SourceGeneratorTests.NormalizeLineEndings(interfaces["TaskPatchProps"]);

        const string expected = """
            export interface TaskPatchProps {
              readonly title?: string;
              readonly notes?: string | null;
              readonly done?: boolean;
              readonly priority?: number | null;
              readonly tags?: readonly string[];
              readonly child?: ChildPatchProps | null;
              readonly due_date?: string;
              readonly requiredField: string;
            }
            """;

        Assert.Equal(SourceGeneratorTests.NormalizeLineEndings(expected), rendered);
    }

    [Theory]
    [InlineData("public Sometimes<object> Raw { get; set; }", "Raw", "Sometimes<object>")]
    [InlineData("public Sometimes<Sometimes<int>> NestedSometimes { get; set; }", "NestedSometimes", "Sometimes<int>")]
    public void SometimesWithUnsupportedInnerTypeEmitsKern001(
        string propertyDeclaration,
        string expectedPropertyName,
        string expectedTypeFragment)
    {
        string source = $$"""
            using Kern.Core;
            using Kern.Inertia;

            namespace SampleApp;

            [KernProps]
            public sealed class BrokenSometimesProps
            {
                public Sometimes<string> OkField { get; set; }
                {{propertyDeclaration}}
            }
            """;

        (ImmutableArray<Diagnostic> diagnostics, _, string generatedSource) = SourceGeneratorTests.RunGenerator(source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("KERN001", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        string message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        Assert.Contains(expectedPropertyName, message, StringComparison.Ordinal);
        Assert.Contains("BrokenSometimesProps", message, StringComparison.Ordinal);
        Assert.Contains(expectedTypeFragment, message, StringComparison.Ordinal);

        string content = SourceGeneratorTests.NormalizeLineEndings(SourceGeneratorTests.ExtractGeneratedContent(generatedSource));
        Assert.Contains("readonly okField?: string;", content, StringComparison.Ordinal);
        Assert.DoesNotContain("any", content, StringComparison.OrdinalIgnoreCase);
    }
}
