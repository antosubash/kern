using System;
using System.Collections.Generic;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Kern.Generators;

internal sealed class PropFieldModel : IEquatable<PropFieldModel>
{
    public PropFieldModel(string name, string typeScriptType, bool isOptional = false)
    {
        Name = name;
        TypeScriptType = typeScriptType;
        IsOptional = isOptional;
    }

    public string Name { get; }

    public string TypeScriptType { get; }

    public bool IsOptional { get; }

    public bool Equals(PropFieldModel? other)
    {
        if (other is null)
        {
            return false;
        }

        return string.Equals(Name, other.Name, StringComparison.Ordinal) &&
            string.Equals(TypeScriptType, other.TypeScriptType, StringComparison.Ordinal) &&
            IsOptional == other.IsOptional;
    }

    public override bool Equals(object? obj) => Equals(obj as PropFieldModel);

    public override int GetHashCode()
    {
        unchecked
        {
            int hash = 17;
            hash = (hash * 31) + StringComparer.Ordinal.GetHashCode(Name);
            hash = (hash * 31) + StringComparer.Ordinal.GetHashCode(TypeScriptType);
            hash = (hash * 31) + IsOptional.GetHashCode();
            return hash;
        }
    }
}

internal sealed class PropTypeModel : IEquatable<PropTypeModel>
{
    public PropTypeModel(string typeName, IReadOnlyList<PropFieldModel> fields)
    {
        TypeName = typeName;
        Fields = fields;
    }

    public string TypeName { get; }

    public IReadOnlyList<PropFieldModel> Fields { get; }

    public bool Equals(PropTypeModel? other)
    {
        if (other is null)
        {
            return false;
        }

        if (!string.Equals(TypeName, other.TypeName, StringComparison.Ordinal) ||
            Fields.Count != other.Fields.Count)
        {
            return false;
        }

        for (int i = 0; i < Fields.Count; i++)
        {
            if (!Fields[i].Equals(other.Fields[i]))
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as PropTypeModel);

    public override int GetHashCode()
    {
        unchecked
        {
            int hash = 17;
            hash = (hash * 31) + StringComparer.Ordinal.GetHashCode(TypeName);
            for (int i = 0; i < Fields.Count; i++)
            {
                hash = (hash * 31) + Fields[i].GetHashCode();
            }

            return hash;
        }
    }
}

internal sealed class PropLocationInfo : IEquatable<PropLocationInfo>
{
    public static readonly PropLocationInfo None = new(string.Empty, default, default);

    public PropLocationInfo(string filePath, TextSpan span, LinePositionSpan lineSpan)
    {
        FilePath = filePath;
        Span = span;
        LineSpan = lineSpan;
    }

    public string FilePath { get; }

    public TextSpan Span { get; }

    public LinePositionSpan LineSpan { get; }

    public static PropLocationInfo FromLocation(Location location)
    {
        if (location.Kind != LocationKind.SourceFile || location.SourceTree is null)
        {
            return None;
        }

        return new PropLocationInfo(
            location.SourceTree.FilePath,
            location.SourceSpan,
            location.GetLineSpan().Span);
    }

    public Location ToLocation()
    {
        if (string.IsNullOrEmpty(FilePath))
        {
            return Location.None;
        }

        return Location.Create(FilePath, Span, LineSpan);
    }

    public bool Equals(PropLocationInfo? other)
    {
        if (other is null)
        {
            return false;
        }

        return string.Equals(FilePath, other.FilePath, StringComparison.Ordinal) &&
            Span.Equals(other.Span) &&
            LineSpan.Equals(other.LineSpan);
    }

    public override bool Equals(object? obj) => Equals(obj as PropLocationInfo);

    public override int GetHashCode()
    {
        unchecked
        {
            int hash = 17;
            hash = (hash * 31) + StringComparer.Ordinal.GetHashCode(FilePath);
            hash = (hash * 31) + Span.GetHashCode();
            hash = (hash * 31) + LineSpan.GetHashCode();
            return hash;
        }
    }
}

internal sealed class PropDiagnosticInfo : IEquatable<PropDiagnosticInfo>
{
    public PropDiagnosticInfo(
        string propertyName,
        string typeName,
        string unsupportedTypeName,
        PropLocationInfo location,
        string diagnosticId = "KERN001")
    {
        PropertyName = propertyName;
        TypeName = typeName;
        UnsupportedTypeName = unsupportedTypeName;
        Location = location;
        DiagnosticId = diagnosticId;
    }

    public string PropertyName { get; }

    public string TypeName { get; }

    public string UnsupportedTypeName { get; }

    public PropLocationInfo Location { get; }

    public string DiagnosticId { get; }

    public bool Equals(PropDiagnosticInfo? other)
    {
        if (other is null)
        {
            return false;
        }

        return string.Equals(PropertyName, other.PropertyName, StringComparison.Ordinal) &&
            string.Equals(TypeName, other.TypeName, StringComparison.Ordinal) &&
            string.Equals(UnsupportedTypeName, other.UnsupportedTypeName, StringComparison.Ordinal) &&
            string.Equals(DiagnosticId, other.DiagnosticId, StringComparison.Ordinal) &&
            Location.Equals(other.Location);
    }

    public override bool Equals(object? obj) => Equals(obj as PropDiagnosticInfo);

    public override int GetHashCode()
    {
        unchecked
        {
            int hash = 17;
            hash = (hash * 31) + StringComparer.Ordinal.GetHashCode(PropertyName);
            hash = (hash * 31) + StringComparer.Ordinal.GetHashCode(TypeName);
            hash = (hash * 31) + StringComparer.Ordinal.GetHashCode(UnsupportedTypeName);
            hash = (hash * 31) + StringComparer.Ordinal.GetHashCode(DiagnosticId);
            hash = (hash * 31) + Location.GetHashCode();
            return hash;
        }
    }
}

internal sealed class PropExtractionResult : IEquatable<PropExtractionResult>
{
    public PropExtractionResult(
        PropTypeModel? model,
        IReadOnlyList<PropDiagnosticInfo> diagnostics,
        bool usesPaginated = false,
        bool usesCursorPage = false,
        bool usesSearchHit = false)
    {
        Model = model;
        Diagnostics = diagnostics;
        UsesPaginated = usesPaginated;
        UsesCursorPage = usesCursorPage;
        UsesSearchHit = usesSearchHit;
    }

    public PropTypeModel? Model { get; }

    public IReadOnlyList<PropDiagnosticInfo> Diagnostics { get; }

    public bool UsesPaginated { get; }

    public bool UsesCursorPage { get; }

    public bool UsesSearchHit { get; }

    public bool Equals(PropExtractionResult? other)
    {
        if (other is null)
        {
            return false;
        }

        if (!Equals(Model, other.Model) ||
            Diagnostics.Count != other.Diagnostics.Count ||
            UsesPaginated != other.UsesPaginated ||
            UsesCursorPage != other.UsesCursorPage ||
            UsesSearchHit != other.UsesSearchHit)
        {
            return false;
        }

        for (int i = 0; i < Diagnostics.Count; i++)
        {
            if (!Diagnostics[i].Equals(other.Diagnostics[i]))
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as PropExtractionResult);

    public override int GetHashCode()
    {
        unchecked
        {
            int hash = 17;
            hash = (hash * 31) + (Model?.GetHashCode() ?? 0);
            hash = (hash * 31) + UsesPaginated.GetHashCode();
            hash = (hash * 31) + UsesCursorPage.GetHashCode();
            hash = (hash * 31) + UsesSearchHit.GetHashCode();
            for (int i = 0; i < Diagnostics.Count; i++)
            {
                hash = (hash * 31) + Diagnostics[i].GetHashCode();
            }

            return hash;
        }
    }
}
