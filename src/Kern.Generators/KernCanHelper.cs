using System;
using System.Collections.Generic;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Kern.Generators;

internal static class KernCanHelper
{
    private const int _maxActionLength = 128;

    public static bool TryFindAttribute(IPropertySymbol property, out AttributeData? attributeData)
    {
        foreach (AttributeData attribute in property.GetAttributes())
        {
            if (attribute.AttributeClass is null)
            {
                continue;
            }

            if (string.Equals(
                TypeScriptTypeMapper.GetFullMetadataName(attribute.AttributeClass),
                TypeScriptTypeMapper.KernCanAttributeMetadataName,
                StringComparison.Ordinal))
            {
                attributeData = attribute;
                return true;
            }
        }

        attributeData = null;
        return false;
    }

    public static bool TryBuildTypeScriptType(
        AttributeData attributeData,
        ITypeSymbol mappedType,
        Func<string, string> formatPropertyName,
        out string tsType,
        out string errorReason)
    {
        if (!TypeScriptTypeMapper.IsStringBooleanDictionary(mappedType, out bool isNullable))
        {
            tsType = string.Empty;
            errorReason = "property type must be a non-null-keyed string-to-bool dictionary (for example, IReadOnlyDictionary<string, bool>).";
            return false;
        }

        if (attributeData.ConstructorArguments.Length != 1 ||
            attributeData.ConstructorArguments[0].Kind != TypedConstantKind.Array)
        {
            tsType = string.Empty;
            errorReason = "expected a string array of capability action keys.";
            return false;
        }

        var values = attributeData.ConstructorArguments[0].Values;
        if (values.IsDefaultOrEmpty)
        {
            tsType = string.Empty;
            errorReason = "at least one capability action key must be specified.";
            return false;
        }

        HashSet<string> seen = new(StringComparer.Ordinal);
        StringBuilder builder = new();
        builder.Append("{ ");

        for (int i = 0; i < values.Length; i++)
        {
            TypedConstant item = values[i];
            if (item.Value is not string action)
            {
                tsType = string.Empty;
                errorReason = "all action keys must be non-null string literals.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(action) ||
                action.Length > _maxActionLength ||
                HasControlChars(action) ||
                !string.Equals(action, action.Trim(), StringComparison.Ordinal))
            {
                tsType = string.Empty;
                errorReason = $"action key '{action}' must be non-blank, <= {_maxActionLength} chars, and contain no control characters or surrounding whitespace.";
                return false;
            }

            if (!seen.Add(action))
            {
                tsType = string.Empty;
                errorReason = $"duplicate action key '{action}'.";
                return false;
            }

            if (i > 0)
            {
                builder.Append("; ");
            }

            builder.Append("readonly ");
            builder.Append(formatPropertyName(action));
            builder.Append(": boolean");
        }

        builder.Append(" }");
        if (isNullable)
        {
            builder.Append(" | null");
        }

        tsType = builder.ToString();
        errorReason = string.Empty;
        return true;
    }

    private static bool HasControlChars(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            if (char.IsControl(value[i]))
            {
                return true;
            }
        }

        return false;
    }
}
