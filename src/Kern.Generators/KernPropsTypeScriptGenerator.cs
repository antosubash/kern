using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Kern.Generators;

/// <summary>
/// Incremental Roslyn source generator that emits strict TypeScript declaration definitions
/// from types annotated with <c>[Kern.Inertia.KernProps]</c>.
/// </summary>
[Generator]
public sealed class KernPropsTypeScriptGenerator : IIncrementalGenerator
{
    private const string _jsonIgnoreAttributeMetadataName = "System.Text.Json.Serialization.JsonIgnoreAttribute";
    private const string _jsonPropertyNameAttributeMetadataName = "System.Text.Json.Serialization.JsonPropertyNameAttribute";
    private const string _generatedFileHintName = "KernGeneratedTypeScriptProps.g.cs";

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<PropExtractionResult> extracted = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                TypeScriptTypeMapper.KernPropsAttributeMetadataName,
                predicate: static (node, _) => node is TypeDeclarationSyntax,
                transform: static (attributeContext, cancellationToken) => ExtractType(attributeContext, cancellationToken))
            .Where(static result => result is not null)!;

        IncrementalValueProvider<ImmutableArray<PropExtractionResult>> collected = extracted.Collect();

        context.RegisterSourceOutput(collected, static (productionContext, results) => EmitOutput(productionContext, results));
    }

    private static PropExtractionResult? ExtractType(
        GeneratorAttributeSyntaxContext attributeContext,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (attributeContext.TargetSymbol is not INamedTypeSymbol typeSymbol)
        {
            return null;
        }

        List<PropFieldModel> fields = [];
        List<PropDiagnosticInfo> diagnostics = [];
        bool usesPaginated = false;
        bool usesCursorPage = false;
        bool usesSearchHit = false;
        HashSet<string> knownPropTypeNames = new(StringComparer.Ordinal)
        {
            TypeScriptTypeMapper.GetFullMetadataName(typeSymbol),
        };

        List<IPropertySymbol> properties = CollectPublicInstanceProperties(typeSymbol, cancellationToken);

        for (int i = 0; i < properties.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            IPropertySymbol property = properties[i];

            if (HasAttribute(property, _jsonIgnoreAttributeMetadataName))
            {
                continue;
            }

            string propName = GetJsonPropertyName(property) ?? ToCamelCase(property.Name);
            bool isOptional = TypeScriptTypeMapper.TryUnwrapSometimes(property.Type, out ITypeSymbol mappedType);

            string tsType;
            if (KernCanHelper.TryFindAttribute(property, out AttributeData? canAttribute) && canAttribute is not null)
            {
                if (!KernCanHelper.TryBuildTypeScriptType(canAttribute, mappedType, FormatTypeScriptPropertyName, out tsType, out string errorReason))
                {
                    Location location = property.Locations.Length > 0 ? property.Locations[0] : Location.None;
                    diagnostics.Add(new PropDiagnosticInfo(
                        property.Name,
                        typeSymbol.Name,
                        errorReason,
                        PropLocationInfo.FromLocation(location),
                        DiagnosticDescriptors.InvalidKernCanAttribute.Id));
                    continue;
                }
            }
            else if (!TypeScriptTypeMapper.TryMap(mappedType, knownPropTypeNames, out tsType, ref usesPaginated, ref usesCursorPage, ref usesSearchHit))
            {
                Location location = property.Locations.Length > 0 ? property.Locations[0] : Location.None;
                string unsupportedTypeName = property.Type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
                diagnostics.Add(new PropDiagnosticInfo(
                    property.Name,
                    typeSymbol.Name,
                    unsupportedTypeName,
                    PropLocationInfo.FromLocation(location)));
                continue;
            }

            fields.Add(new PropFieldModel(propName, tsType, isOptional));
        }

        PropTypeModel model = new(typeSymbol.Name, fields);
        return new PropExtractionResult(model, diagnostics, usesPaginated, usesCursorPage, usesSearchHit);
    }

    private static List<IPropertySymbol> CollectPublicInstanceProperties(
        INamedTypeSymbol typeSymbol,
        CancellationToken cancellationToken)
    {
        List<IPropertySymbol> collected = [];
        HashSet<string> seenNames = new(StringComparer.Ordinal);
        List<INamedTypeSymbol> hierarchy = [];

        for (INamedTypeSymbol? current = typeSymbol;
             current is not null &&
             current.SpecialType != SpecialType.System_Object &&
             current.SpecialType != SpecialType.System_ValueType;
             current = current.BaseType)
        {
            hierarchy.Add(current);
        }

        for (int h = 0; h < hierarchy.Count; h++)
        {
            List<IPropertySymbol> declared = [];
            foreach (ISymbol member in hierarchy[h].GetMembers())
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (member is not IPropertySymbol property)
                {
                    continue;
                }

                if (property.IsStatic ||
                    property.IsIndexer ||
                    property.DeclaredAccessibility != Accessibility.Public ||
                    property.GetMethod is null ||
                    property.GetMethod.DeclaredAccessibility != Accessibility.Public)
                {
                    continue;
                }

                if (seenNames.Add(property.Name))
                {
                    declared.Add(property);
                }
            }

            declared.Reverse();
            collected.AddRange(declared);
        }

        collected.Reverse();
        return collected;
    }

    private static void EmitOutput(
        SourceProductionContext productionContext,
        ImmutableArray<PropExtractionResult> results)
    {
        List<PropTypeModel> types = [];
        HashSet<string> seenTypes = new(StringComparer.Ordinal);
        bool usesPaginated = false;
        bool usesCursorPage = false;
        bool usesSearchHit = false;

        for (int i = 0; i < results.Length; i++)
        {
            PropExtractionResult result = results[i];
            usesPaginated |= result.UsesPaginated;
            usesCursorPage |= result.UsesCursorPage;
            usesSearchHit |= result.UsesSearchHit;

            for (int d = 0; d < result.Diagnostics.Count; d++)
            {
                PropDiagnosticInfo diagnosticInfo = result.Diagnostics[d];
                DiagnosticDescriptor descriptor = string.Equals(
                    diagnosticInfo.DiagnosticId,
                    DiagnosticDescriptors.InvalidKernCanAttribute.Id,
                    StringComparison.Ordinal)
                    ? DiagnosticDescriptors.InvalidKernCanAttribute
                    : DiagnosticDescriptors.UnsupportedPropType;
                productionContext.ReportDiagnostic(Diagnostic.Create(
                    descriptor,
                    diagnosticInfo.Location.ToLocation(),
                    diagnosticInfo.PropertyName,
                    diagnosticInfo.TypeName,
                    diagnosticInfo.UnsupportedTypeName));
            }

            if (result.Model is not null && seenTypes.Add(result.Model.TypeName))
            {
                types.Add(result.Model);
            }
        }

        List<KeyValuePair<string, string>> renderedInterfaces = new(types.Count + 4);
        for (int i = 0; i < types.Count; i++)
        {
            PropTypeModel typeModel = types[i];
            renderedInterfaces.Add(new KeyValuePair<string, string>(typeModel.TypeName, RenderInterface(typeModel)));
        }

        if (usesCursorPage && seenTypes.Add("CursorPage"))
        {
            renderedInterfaces.Add(new KeyValuePair<string, string>(
                "CursorPage",
                "export interface CursorPage<T> {\n" +
                "  readonly items: readonly T[];\n" +
                "  readonly perPage: number;\n" +
                "  readonly nextCursor: string | null;\n" +
                "  readonly prevCursor: string | null;\n" +
                "  readonly hasMore: boolean;\n" +
                "}"));
        }

        if (usesPaginated && seenTypes.Add("Paginated"))
        {
            renderedInterfaces.Add(new KeyValuePair<string, string>(
                "Paginated",
                "export interface Paginated<T> {\n" +
                "  readonly items: readonly T[];\n" +
                "  readonly page: number;\n" +
                "  readonly perPage: number;\n" +
                "  readonly total: number;\n" +
                "  readonly totalPages: number;\n" +
                "  readonly hasNext: boolean;\n" +
                "  readonly hasPrevious: boolean;\n" +
                "}"));
        }

        if (usesSearchHit && seenTypes.Add("SearchHeadlineSegment"))
        {
            renderedInterfaces.Add(new KeyValuePair<string, string>(
                "SearchHeadlineSegment",
                "export interface SearchHeadlineSegment {\n" +
                "  readonly text: string;\n" +
                "  readonly isMatch: boolean;\n" +
                "}"));
        }

        if (usesSearchHit && seenTypes.Add("SearchHit"))
        {
            renderedInterfaces.Add(new KeyValuePair<string, string>(
                "SearchHit",
                "export interface SearchHit<T> {\n" +
                "  readonly item: T;\n" +
                "  readonly rank: number;\n" +
                "  readonly headline: readonly SearchHeadlineSegment[];\n" +
                "}"));
        }

        renderedInterfaces.Sort(static (left, right) => string.CompareOrdinal(left.Key, right.Key));

        StringBuilder fullContent = new();
        fullContent.Append("// <auto-generated />\n");
        fullContent.Append("// Generated by Kern.Generators from [KernProps] types. Do not edit manually.\n");

        for (int i = 0; i < renderedInterfaces.Count; i++)
        {
            fullContent.Append('\n');
            fullContent.Append(renderedInterfaces[i].Value);
            fullContent.Append('\n');
        }

        string source = RenderGeneratedClass(fullContent.ToString(), renderedInterfaces);
        productionContext.AddSource(_generatedFileHintName, SourceText.From(source, Encoding.UTF8));
    }

    private static string RenderInterface(PropTypeModel typeModel)
    {
        StringBuilder builder = new();
        builder.Append("export interface ");
        builder.Append(typeModel.TypeName);
        builder.Append(" {\n");

        for (int i = 0; i < typeModel.Fields.Count; i++)
        {
            PropFieldModel field = typeModel.Fields[i];
            builder.Append("  readonly ");
            builder.Append(FormatTypeScriptPropertyName(field.Name));
            if (field.IsOptional)
            {
                builder.Append('?');
            }

            builder.Append(": ");
            builder.Append(field.TypeScriptType);
            builder.Append(";\n");
        }

        builder.Append('}');
        return builder.ToString();
    }

    private static string RenderGeneratedClass(
        string fullContent,
        List<KeyValuePair<string, string>> renderedInterfaces)
    {
        StringBuilder builder = new();
        builder.Append("// <auto-generated />\n");
        builder.Append("#nullable enable\n\n");
        builder.Append("namespace Kern.Generators;\n\n");
        builder.Append("/// <summary>\n");
        builder.Append("/// Compile-time TypeScript interface definitions generated from <c>[KernProps]</c> types.\n");
        builder.Append("/// </summary>\n");
        builder.Append("internal static class KernGeneratedTypeScriptProps\n");
        builder.Append("{\n");
        builder.Append("    /// <summary>\n");
        builder.Append("    /// Full generated TypeScript declaration (<c>.d.ts</c>) content for this assembly.\n");
        builder.Append("    /// </summary>\n");
        builder.Append("    public const string Content = ");
        builder.Append(ToVerbatimStringLiteral(fullContent));
        builder.Append(";\n\n");
        builder.Append("    /// <summary>\n");
        builder.Append("    /// Individual generated TypeScript interfaces keyed by C# type name.\n");
        builder.Append("    /// </summary>\n");
        builder.Append("    public static readonly global::System.Collections.Generic.IReadOnlyDictionary<string, string> Interfaces =\n");
        builder.Append("        new global::System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(\n");
        builder.Append("            new global::System.Collections.Generic.Dictionary<string, string>(global::System.StringComparer.Ordinal)\n");
        builder.Append("            {\n");

        for (int i = 0; i < renderedInterfaces.Count; i++)
        {
            KeyValuePair<string, string> entry = renderedInterfaces[i];
            builder.Append("                [");
            builder.Append(ToVerbatimStringLiteral(entry.Key));
            builder.Append("] = ");
            builder.Append(ToVerbatimStringLiteral(entry.Value));
            builder.Append(",\n");
        }

        builder.Append("            });\n");
        builder.Append("}\n");
        return builder.ToString();
    }

    private static bool HasAttribute(IPropertySymbol property, string fullMetadataName)
    {
        foreach (AttributeData attribute in property.GetAttributes())
        {
            if (attribute.AttributeClass is null)
            {
                continue;
            }

            if (string.Equals(
                TypeScriptTypeMapper.GetFullMetadataName(attribute.AttributeClass),
                fullMetadataName,
                StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string? GetJsonPropertyName(IPropertySymbol property)
    {
        foreach (AttributeData attribute in property.GetAttributes())
        {
            if (attribute.AttributeClass is null)
            {
                continue;
            }

            if (!string.Equals(
                TypeScriptTypeMapper.GetFullMetadataName(attribute.AttributeClass),
                _jsonPropertyNameAttributeMetadataName,
                StringComparison.Ordinal))
            {
                continue;
            }

            if (attribute.ConstructorArguments.Length == 1 &&
                attribute.ConstructorArguments[0].Value is string name &&
                !string.IsNullOrEmpty(name))
            {
                return name;
            }
        }

        return null;
    }

    private static string ToCamelCase(string name)
    {
        if (string.IsNullOrEmpty(name) || !char.IsUpper(name[0]))
        {
            return name;
        }

        char[] chars = name.ToCharArray();

        for (int i = 0; i < chars.Length; i++)
        {
            if (i == 1 && !char.IsUpper(chars[i]))
            {
                break;
            }

            bool hasNext = i + 1 < chars.Length;
            if (i > 0 && hasNext && !char.IsUpper(chars[i + 1]))
            {
                if (char.IsSeparator(chars[i + 1]))
                {
                    chars[i] = char.ToLowerInvariant(chars[i]);
                }

                break;
            }

            chars[i] = char.ToLowerInvariant(chars[i]);
        }

        return new string(chars);
    }

    private static string FormatTypeScriptPropertyName(string name)
    {
        if (IsValidIdentifier(name))
        {
            return name;
        }

        StringBuilder escaped = new(name.Length + 2);
        escaped.Append('"');
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (c == '\\' || c == '"')
            {
                escaped.Append('\\');
            }

            escaped.Append(c);
        }

        escaped.Append('"');
        return escaped.ToString();
    }

    private static bool IsValidIdentifier(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        char first = name[0];
        if (!IsIdentifierStart(first))
        {
            return false;
        }

        for (int i = 1; i < name.Length; i++)
        {
            char c = name[i];
            if (!IsIdentifierStart(c) && (c < '0' || c > '9'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsIdentifierStart(char c) =>
        (c >= 'a' && c <= 'z') ||
        (c >= 'A' && c <= 'Z') ||
        c == '_' ||
        c == '$';

    private static string ToVerbatimStringLiteral(string value)
    {
        StringBuilder builder = new(value.Length + 8);
        builder.Append("@\"");
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '"')
            {
                builder.Append("\"\"");
            }
            else
            {
                builder.Append(c);
            }
        }

        builder.Append('"');
        return builder.ToString();
    }
}
