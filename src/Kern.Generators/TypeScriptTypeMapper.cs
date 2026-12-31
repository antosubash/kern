using System;
using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace Kern.Generators;

internal static class TypeScriptTypeMapper
{
    internal const string KernPropsAttributeMetadataName = "Kern.Inertia.KernPropsAttribute";
    internal const string KernCanAttributeMetadataName = "Kern.Inertia.KernCanAttribute";
    internal const string SometimesTypeMetadataName = "Kern.Core.Sometimes`1";
    internal const string PaginatedTypeMetadataName = "Kern.Core.Pagination.Paginated`1";
    internal const string CursorPageTypeMetadataName = "Kern.Core.Pagination.CursorPage`1";
    internal const string SearchHitTypeMetadataName = "Kern.Core.Search.SearchHit`1";
    internal const string SearchHeadlineSegmentTypeMetadataName = "Kern.Core.Search.SearchHeadlineSegment";

    private static readonly HashSet<string> _stringBclTypes = new(StringComparer.Ordinal)
    {
        "System.Guid",
        "System.DateTime",
        "System.DateTimeOffset",
        "System.DateOnly",
        "System.TimeOnly",
        "System.TimeSpan",
        "System.Uri",
    };

    private static readonly HashSet<string> _collectionDefinitions = new(StringComparer.Ordinal)
    {
        "System.Collections.Generic.IEnumerable`1",
        "System.Collections.Generic.IReadOnlyCollection`1",
        "System.Collections.Generic.IReadOnlyList`1",
        "System.Collections.Generic.ICollection`1",
        "System.Collections.Generic.IList`1",
        "System.Collections.Generic.List`1",
        "System.Collections.Generic.HashSet`1",
        "System.Collections.Generic.ISet`1",
        "System.Collections.Generic.IReadOnlySet`1",
        "System.Collections.ObjectModel.Collection`1",
        "System.Collections.ObjectModel.ReadOnlyCollection`1",
    };

    private static readonly HashSet<string> _dictionaryDefinitions = new(StringComparer.Ordinal)
    {
        "System.Collections.Generic.IDictionary`2",
        "System.Collections.Generic.IReadOnlyDictionary`2",
        "System.Collections.Generic.Dictionary`2",
    };

    public static bool TryMap(
        ITypeSymbol symbol,
        ISet<string> knownPropTypeNames,
        out string tsType,
        ref bool usesPaginated,
        ref bool usesCursorPage,
        ref bool usesSearchHit)
    {
        if (symbol is INamedTypeSymbol nullableNamed &&
            nullableNamed.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T &&
            nullableNamed.TypeArguments.Length == 1)
        {
            if (!TryMap(nullableNamed.TypeArguments[0], knownPropTypeNames, out string innerType, ref usesPaginated, ref usesCursorPage, ref usesSearchHit))
            {
                tsType = string.Empty;
                return false;
            }

            tsType = AppendNull(innerType);
            return true;
        }

        if (symbol.IsReferenceType && symbol.NullableAnnotation == NullableAnnotation.Annotated)
        {
            ITypeSymbol nonNullableSymbol = symbol.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
            if (!TryMap(nonNullableSymbol, knownPropTypeNames, out string innerType, ref usesPaginated, ref usesCursorPage, ref usesSearchHit))
            {
                tsType = string.Empty;
                return false;
            }

            tsType = AppendNull(innerType);
            return true;
        }

        if (TryMapSpecialType(symbol.SpecialType, out tsType))
        {
            return true;
        }

        if (symbol.TypeKind == TypeKind.Enum)
        {
            tsType = "number";
            return true;
        }

        if (symbol is IArrayTypeSymbol arraySymbol)
        {
            if (arraySymbol.Rank != 1)
            {
                tsType = string.Empty;
                return false;
            }

            if (!TryMap(arraySymbol.ElementType, knownPropTypeNames, out string elementType, ref usesPaginated, ref usesCursorPage, ref usesSearchHit))
            {
                tsType = string.Empty;
                return false;
            }

            tsType = FormatArrayType(elementType);
            return true;
        }

        if (symbol is INamedTypeSymbol namedSymbol)
        {
            string fullMetadataName = GetFullMetadataName(namedSymbol);
            if (_stringBclTypes.Contains(fullMetadataName))
            {
                tsType = "string";
                return true;
            }

            if (string.Equals(fullMetadataName, SearchHeadlineSegmentTypeMetadataName, StringComparison.Ordinal))
            {
                usesSearchHit = true;
                tsType = "SearchHeadlineSegment";
                return true;
            }

            if (namedSymbol.IsGenericType)
            {
                return TryMapGenericType(namedSymbol, knownPropTypeNames, out tsType, ref usesPaginated, ref usesCursorPage, ref usesSearchHit);
            }

            if (IsKnownPropType(namedSymbol, fullMetadataName, knownPropTypeNames))
            {
                tsType = namedSymbol.Name;
                return true;
            }
        }

        tsType = string.Empty;
        return false;
    }

    internal static bool TryUnwrapSometimes(ITypeSymbol symbol, out ITypeSymbol innerType)
    {
        if (symbol is INamedTypeSymbol namedSymbol &&
            namedSymbol.IsGenericType &&
            namedSymbol.TypeArguments.Length == 1 &&
            string.Equals(
                GetFullMetadataName(namedSymbol.OriginalDefinition),
                SometimesTypeMetadataName,
                StringComparison.Ordinal))
        {
            innerType = namedSymbol.TypeArguments[0];
            return true;
        }

        innerType = symbol;
        return false;
    }

    internal static bool IsStringBooleanDictionary(ITypeSymbol symbol, out bool isNullable)
    {
        isNullable = false;
        ITypeSymbol target = symbol;

        if (target.IsReferenceType && target.NullableAnnotation == NullableAnnotation.Annotated)
        {
            isNullable = true;
            target = target.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        }

        if (target is not INamedTypeSymbol namedSymbol ||
            !namedSymbol.IsGenericType ||
            namedSymbol.TypeArguments.Length != 2)
        {
            return false;
        }

        string definitionName = GetFullMetadataName(namedSymbol.OriginalDefinition);
        if (!_dictionaryDefinitions.Contains(definitionName))
        {
            return false;
        }

        ITypeSymbol keySymbol = namedSymbol.TypeArguments[0];
        ITypeSymbol valueSymbol = namedSymbol.TypeArguments[1];

        return keySymbol.SpecialType == SpecialType.System_String &&
            keySymbol.NullableAnnotation != NullableAnnotation.Annotated &&
            valueSymbol.SpecialType == SpecialType.System_Boolean;
    }

    internal static bool HasKernPropsAttribute(ITypeSymbol symbol)
    {
        foreach (AttributeData attribute in symbol.GetAttributes())
        {
            if (attribute.AttributeClass is null)
            {
                continue;
            }

            if (string.Equals(
                GetFullMetadataName(attribute.AttributeClass),
                KernPropsAttributeMetadataName,
                StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static string GetFullMetadataName(INamedTypeSymbol symbol)
    {
        if (symbol.ContainingType is not null)
        {
            return GetFullMetadataName(symbol.ContainingType) + "+" + symbol.MetadataName;
        }

        if (symbol.ContainingNamespace is null || symbol.ContainingNamespace.IsGlobalNamespace)
        {
            return symbol.MetadataName;
        }

        return symbol.ContainingNamespace.ToDisplayString() + "." + symbol.MetadataName;
    }

    private static bool TryMapSpecialType(SpecialType specialType, out string tsType)
    {
        switch (specialType)
        {
            case SpecialType.System_String:
            case SpecialType.System_Char:
                tsType = "string";
                return true;
            case SpecialType.System_Boolean:
                tsType = "boolean";
                return true;
            case SpecialType.System_Byte:
            case SpecialType.System_SByte:
            case SpecialType.System_Int16:
            case SpecialType.System_UInt16:
            case SpecialType.System_Int32:
            case SpecialType.System_UInt32:
            case SpecialType.System_Int64:
            case SpecialType.System_UInt64:
            case SpecialType.System_Single:
            case SpecialType.System_Double:
            case SpecialType.System_Decimal:
                tsType = "number";
                return true;
            default:
                tsType = string.Empty;
                return false;
        }
    }

    private static bool TryMapGenericType(
        INamedTypeSymbol namedSymbol,
        ISet<string> knownPropTypeNames,
        out string tsType,
        ref bool usesPaginated,
        ref bool usesCursorPage,
        ref bool usesSearchHit)
    {
        string definitionName = GetFullMetadataName(namedSymbol.OriginalDefinition);

        if (string.Equals(definitionName, PaginatedTypeMetadataName, StringComparison.Ordinal) &&
            namedSymbol.TypeArguments.Length == 1)
        {
            if (!TryMap(namedSymbol.TypeArguments[0], knownPropTypeNames, out string itemType, ref usesPaginated, ref usesCursorPage, ref usesSearchHit))
            {
                tsType = string.Empty;
                return false;
            }

            usesPaginated = true;
            tsType = $"Paginated<{itemType}>";
            return true;
        }

        if (string.Equals(definitionName, CursorPageTypeMetadataName, StringComparison.Ordinal) &&
            namedSymbol.TypeArguments.Length == 1)
        {
            if (!TryMap(namedSymbol.TypeArguments[0], knownPropTypeNames, out string itemType, ref usesPaginated, ref usesCursorPage, ref usesSearchHit))
            {
                tsType = string.Empty;
                return false;
            }

            usesCursorPage = true;
            tsType = $"CursorPage<{itemType}>";
            return true;
        }

        if (string.Equals(definitionName, SearchHitTypeMetadataName, StringComparison.Ordinal) &&
            namedSymbol.TypeArguments.Length == 1)
        {
            if (!TryMap(namedSymbol.TypeArguments[0], knownPropTypeNames, out string itemType, ref usesPaginated, ref usesCursorPage, ref usesSearchHit))
            {
                tsType = string.Empty;
                return false;
            }

            usesSearchHit = true;
            tsType = $"SearchHit<{itemType}>";
            return true;
        }

        if (_collectionDefinitions.Contains(definitionName) && namedSymbol.TypeArguments.Length == 1)
        {
            if (!TryMap(namedSymbol.TypeArguments[0], knownPropTypeNames, out string elementType, ref usesPaginated, ref usesCursorPage, ref usesSearchHit))
            {
                tsType = string.Empty;
                return false;
            }

            tsType = FormatArrayType(elementType);
            return true;
        }

        if (_dictionaryDefinitions.Contains(definitionName) && namedSymbol.TypeArguments.Length == 2)
        {
            ITypeSymbol keySymbol = namedSymbol.TypeArguments[0];
            if (keySymbol.SpecialType != SpecialType.System_String ||
                keySymbol.NullableAnnotation == NullableAnnotation.Annotated)
            {
                tsType = string.Empty;
                return false;
            }

            if (!TryMap(namedSymbol.TypeArguments[1], knownPropTypeNames, out string valueType, ref usesPaginated, ref usesCursorPage, ref usesSearchHit))
            {
                tsType = string.Empty;
                return false;
            }

            tsType = $"Readonly<Record<string, {valueType}>>";
            return true;
        }

        tsType = string.Empty;
        return false;
    }

    private static bool IsKnownPropType(
        INamedTypeSymbol namedSymbol,
        string fullMetadataName,
        ISet<string> knownPropTypeNames)
    {
        if (HasKernPropsAttribute(namedSymbol))
        {
            return true;
        }

        if (knownPropTypeNames.Count == 0)
        {
            return false;
        }

        if (knownPropTypeNames.Contains(fullMetadataName))
        {
            return true;
        }

        string displayName = namedSymbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        return knownPropTypeNames.Contains(displayName);
    }

    private static string FormatArrayType(string elementType)
    {
        if (elementType.IndexOf('|') >= 0 ||
            elementType.StartsWith("readonly ", StringComparison.Ordinal))
        {
            return $"readonly ({elementType})[]";
        }

        return $"readonly {elementType}[]";
    }

    private static string AppendNull(string tsType)
    {
        if (tsType.EndsWith(" | null", StringComparison.Ordinal))
        {
            return tsType;
        }

        return $"{tsType} | null";
    }
}
