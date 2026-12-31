using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Kern.Generators;

/// <summary>
/// Incremental Roslyn source generator that emits strongly-typed <c>KernPermission</c> and
/// <c>KernRole</c> handle registries and TypeScript union types from enums annotated with
/// <c>[Kern.Core.Permissions.KernPermissions]</c> or <c>[Kern.Core.Permissions.KernRoles]</c>.
/// </summary>
[Generator]
public sealed class KernPermissionsGenerator : IIncrementalGenerator
{
    internal const string KernPermissionsAttributeMetadataName = "Kern.Core.Permissions.KernPermissionsAttribute";
    internal const string KernRolesAttributeMetadataName = "Kern.Core.Permissions.KernRolesAttribute";
    internal const string KernKeyAttributeMetadataName = "Kern.Core.Permissions.KernKeyAttribute";
    internal const string DescriptionAttributeMetadataName = "System.ComponentModel.DescriptionAttribute";

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<PermissionEnumExtractionResult> permissionEnums = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                KernPermissionsAttributeMetadataName,
                predicate: static (node, _) => node is EnumDeclarationSyntax,
                transform: static (ctx, ct) => ExtractEnum(ctx, isRole: false, ct))
            .Where(static result => result is not null)!;

        IncrementalValuesProvider<PermissionEnumExtractionResult> roleEnums = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                KernRolesAttributeMetadataName,
                predicate: static (node, _) => node is EnumDeclarationSyntax,
                transform: static (ctx, ct) => ExtractEnum(ctx, isRole: true, ct))
            .Where(static result => result is not null)!;

        context.RegisterSourceOutput(permissionEnums.Collect(), static (spc, results) => EmitPermissions(spc, results));
        context.RegisterSourceOutput(roleEnums.Collect(), static (spc, results) => EmitRoles(spc, results));
    }

    private static PermissionEnumExtractionResult? ExtractEnum(
        GeneratorAttributeSyntaxContext context,
        bool isRole,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (context.TargetSymbol is not INamedTypeSymbol enumSymbol)
        {
            return null;
        }

        List<PermissionDiagnosticInfo> diagnostics = [];
        Location enumLocation = enumSymbol.Locations.Length > 0 ? enumSymbol.Locations[0] : Location.None;

        string enumName = enumSymbol.Name;
        string? ns = enumSymbol.ContainingNamespace.IsGlobalNamespace
            ? null
            : enumSymbol.ContainingNamespace.ToDisplayString();
        string accessibility = enumSymbol.DeclaredAccessibility == Accessibility.Public ? "public" : "internal";

        string generatedClassName = ResolveGeneratedClassName(context.Attributes, enumName);
        if (!SyntaxFacts.IsValidIdentifier(generatedClassName) || string.Equals(generatedClassName, enumName, StringComparison.Ordinal))
        {
            diagnostics.Add(new PermissionDiagnosticInfo(
                enumName,
                $"GeneratedClassName '{generatedClassName}' must be a valid C# identifier distinct from '{enumName}'.",
                PropLocationInfo.FromLocation(enumLocation)));
            return new PermissionEnumExtractionResult(null, diagnostics);
        }

        List<PermissionMemberModel> members = [];
        HashSet<string> seenKeys = new(StringComparer.Ordinal);

        foreach (ISymbol member in enumSymbol.GetMembers())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (member is not IFieldSymbol field || !field.HasConstantValue)
            {
                continue;
            }

            Location memberLocation = field.Locations.Length > 0 ? field.Locations[0] : enumLocation;
            string? explicitKey = GetKernKey(field);
            string key = explicitKey ?? (isRole ? field.Name : ToDotLowerCase(field.Name));

            if (!ValidateKey(key, isRole, out string keyError))
            {
                diagnostics.Add(new PermissionDiagnosticInfo(
                    enumName,
                    $"Member '{field.Name}' resolved to invalid key '{key}': {keyError}",
                    PropLocationInfo.FromLocation(memberLocation)));
                continue;
            }

            if (!seenKeys.Add(key))
            {
                diagnostics.Add(new PermissionDiagnosticInfo(
                    enumName,
                    $"Member '{field.Name}' collides with duplicate key '{key}'.",
                    PropLocationInfo.FromLocation(memberLocation)));
                continue;
            }

            string? description = GetDescription(field);
            members.Add(new PermissionMemberModel(field.Name, key, description));
        }

        if (members.Count == 0 && diagnostics.Count == 0)
        {
            diagnostics.Add(new PermissionDiagnosticInfo(
                enumName,
                "Enum must declare at least one member.",
                PropLocationInfo.FromLocation(enumLocation)));
            return new PermissionEnumExtractionResult(null, diagnostics);
        }

        PermissionEnumModel model = new(enumName, generatedClassName, ns, accessibility, isRole, members);
        return new PermissionEnumExtractionResult(model, diagnostics);
    }

    private static void EmitPermissions(
        SourceProductionContext context,
        ImmutableArray<PermissionEnumExtractionResult> results)
    {
        List<PermissionEnumModel> validModels = [];

        foreach (PermissionEnumExtractionResult result in results)
        {
            ReportDiagnostics(context, result.Diagnostics);
            if (result.Model is not null && result.Diagnostics.Count == 0)
            {
                validModels.Add(result.Model);
            }
        }

        validModels.Sort(static (a, b) => string.CompareOrdinal(a.FullTypeKey, b.FullTypeKey));

        foreach (PermissionEnumModel model in validModels)
        {
            string source = GeneratePermissionRegistrySource(model);
            context.AddSource($"{model.HintPrefix}.g.cs", SourceText.From(source, Encoding.UTF8));
        }

        if (validModels.Count > 0)
        {
            string tsSource = GenerateTypeScriptPermissionsSource(validModels);
            context.AddSource("KernGeneratedTypeScriptPermissions.g.cs", SourceText.From(tsSource, Encoding.UTF8));
        }
    }

    private static void EmitRoles(
        SourceProductionContext context,
        ImmutableArray<PermissionEnumExtractionResult> results)
    {
        List<PermissionEnumModel> validModels = [];

        foreach (PermissionEnumExtractionResult result in results)
        {
            ReportDiagnostics(context, result.Diagnostics);
            if (result.Model is not null && result.Diagnostics.Count == 0)
            {
                validModels.Add(result.Model);
            }
        }

        validModels.Sort(static (a, b) => string.CompareOrdinal(a.FullTypeKey, b.FullTypeKey));

        foreach (PermissionEnumModel model in validModels)
        {
            string source = GenerateRoleRegistrySource(model);
            context.AddSource($"{model.HintPrefix}.g.cs", SourceText.From(source, Encoding.UTF8));
        }
    }

    private static void ReportDiagnostics(
        SourceProductionContext context,
        IReadOnlyList<PermissionDiagnosticInfo> diagnostics)
    {
        for (int i = 0; i < diagnostics.Count; i++)
        {
            PermissionDiagnosticInfo info = diagnostics[i];
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.InvalidKernPermissionOrRoleDeclaration,
                info.Location.ToLocation(),
                info.EnumName,
                info.Reason));
        }
    }

    private static string GeneratePermissionRegistrySource(PermissionEnumModel model)
    {
        StringBuilder sb = new();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();

        if (!string.IsNullOrEmpty(model.Namespace))
        {
            sb.Append("namespace ").Append(model.Namespace).AppendLine(";");
            sb.AppendLine();
        }

        sb.Append(model.Accessibility).Append(" static class ").AppendLine(model.GeneratedClassName);
        sb.AppendLine("{");

        foreach (PermissionMemberModel member in model.Members)
        {
            sb.Append("    public static readonly global::Kern.Core.Permissions.KernPermission ")
              .Append(member.MemberName)
              .Append(" = new(")
              .Append(SymbolDisplay.FormatLiteral(member.Key, quote: true))
              .AppendLine(");");
        }

        sb.AppendLine();
        sb.AppendLine("    public static global::System.Collections.Generic.IReadOnlyList<global::Kern.Core.Permissions.KernPermissionDescriptor> All { get; } =");
        sb.AppendLine("    [");
        foreach (PermissionMemberModel member in model.Members)
        {
            string descLiteral = member.Description is null
                ? "null"
                : SymbolDisplay.FormatLiteral(member.Description, quote: true);
            sb.Append("        new global::Kern.Core.Permissions.KernPermissionDescriptor(")
              .Append(member.MemberName)
              .Append(", ")
              .Append(descLiteral)
              .AppendLine("),");
        }

        sb.AppendLine("    ];");
        sb.AppendLine();
        sb.Append("    public static global::Kern.Core.Permissions.KernPermission ToKernPermission(this ")
          .Append(model.EnumName)
          .AppendLine(" permission) => permission switch");
        sb.AppendLine("    {");
        foreach (PermissionMemberModel member in model.Members)
        {
            sb.Append("        ")
              .Append(model.EnumName).Append('.').Append(member.MemberName)
              .Append(" => ").Append(member.MemberName).AppendLine(",");
        }

        sb.Append("        _ => throw new global::System.ArgumentOutOfRangeException(nameof(permission), permission, ")
          .Append(SymbolDisplay.FormatLiteral($"Unknown {model.EnumName} value.", quote: true))
          .AppendLine("),");
        sb.AppendLine("    };");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string GenerateRoleRegistrySource(PermissionEnumModel model)
    {
        StringBuilder sb = new();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();

        if (!string.IsNullOrEmpty(model.Namespace))
        {
            sb.Append("namespace ").Append(model.Namespace).AppendLine(";");
            sb.AppendLine();
        }

        sb.Append(model.Accessibility).Append(" static class ").AppendLine(model.GeneratedClassName);
        sb.AppendLine("{");

        foreach (PermissionMemberModel member in model.Members)
        {
            sb.Append("    public static readonly global::Kern.Core.Permissions.KernRole ")
              .Append(member.MemberName)
              .Append(" = new(")
              .Append(SymbolDisplay.FormatLiteral(member.Key, quote: true))
              .AppendLine(");");
        }

        sb.AppendLine();
        sb.AppendLine("    public static global::System.Collections.Generic.IReadOnlyList<global::Kern.Core.Permissions.KernRole> All { get; } =");
        sb.AppendLine("    [");
        foreach (PermissionMemberModel member in model.Members)
        {
            sb.Append("        ").Append(member.MemberName).AppendLine(",");
        }

        sb.AppendLine("    ];");
        sb.AppendLine();
        sb.Append("    public static global::Kern.Core.Permissions.KernRole ToKernRole(this ")
          .Append(model.EnumName)
          .AppendLine(" role) => role switch");
        sb.AppendLine("    {");
        foreach (PermissionMemberModel member in model.Members)
        {
            sb.Append("        ")
              .Append(model.EnumName).Append('.').Append(member.MemberName)
              .Append(" => ").Append(member.MemberName).AppendLine(",");
        }

        sb.Append("        _ => throw new global::System.ArgumentOutOfRangeException(nameof(role), role, ")
          .Append(SymbolDisplay.FormatLiteral($"Unknown {model.EnumName} value.", quote: true))
          .AppendLine("),");
        sb.AppendLine("    };");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string GenerateTypeScriptPermissionsSource(List<PermissionEnumModel> models)
    {
        StringBuilder ts = new();
        ts.AppendLine("// Auto-generated by Kern.Generators. Do not edit manually.");
        ts.AppendLine();

        for (int i = 0; i < models.Count; i++)
        {
            PermissionEnumModel model = models[i];
            StringBuilder singleLine = new();
            singleLine.Append("export type ").Append(model.EnumName).Append(" = ");
            for (int m = 0; m < model.Members.Count; m++)
            {
                if (m > 0)
                {
                    singleLine.Append(" | ");
                }

                singleLine.Append('"').Append(model.Members[m].Key).Append('"');
            }

            singleLine.Append(';');

            if (singleLine.Length <= 100)
            {
                ts.AppendLine(singleLine.ToString());
            }
            else
            {
                ts.Append("export type ").Append(model.EnumName).AppendLine(" =");
                for (int m = 0; m < model.Members.Count; m++)
                {
                    ts.Append("  | \"").Append(model.Members[m].Key).Append('"');
                    if (m == model.Members.Count - 1)
                    {
                        ts.Append(';');
                    }

                    ts.AppendLine();
                }
            }
        }

        StringBuilder cs = new();
        cs.AppendLine("// <auto-generated/>");
        cs.AppendLine("#nullable enable");
        cs.AppendLine();
        cs.AppendLine("namespace Kern.Generated;");
        cs.AppendLine();
        cs.AppendLine("public static class KernGeneratedTypeScriptPermissions");
        cs.AppendLine("{");
        cs.Append("    public const string Content = ")
          .Append(SymbolDisplay.FormatLiteral(ts.ToString(), quote: true))
          .AppendLine(";");
        cs.AppendLine("}");
        return cs.ToString();
    }

    private static string ResolveGeneratedClassName(ImmutableArray<AttributeData> attributes, string enumName)
    {
        foreach (AttributeData attr in attributes)
        {
            foreach (KeyValuePair<string, TypedConstant> named in attr.NamedArguments)
            {
                if (string.Equals(named.Key, "GeneratedClassName", StringComparison.Ordinal)
                    && named.Value.Value is string customName
                    && !string.IsNullOrWhiteSpace(customName))
                {
                    return customName.Trim();
                }
            }
        }

        return enumName.EndsWith("s", StringComparison.Ordinal)
            ? enumName + "Registry"
            : enumName + "s";
    }

    private static string? GetKernKey(IFieldSymbol field)
    {
        foreach (AttributeData attr in field.GetAttributes())
        {
            if (string.Equals(attr.AttributeClass?.ToDisplayString(), KernKeyAttributeMetadataName, StringComparison.Ordinal)
                && attr.ConstructorArguments.Length == 1
                && attr.ConstructorArguments[0].Value is string key)
            {
                return key;
            }
        }

        return null;
    }

    private static string? GetDescription(IFieldSymbol field)
    {
        foreach (AttributeData attr in field.GetAttributes())
        {
            if (string.Equals(attr.AttributeClass?.ToDisplayString(), DescriptionAttributeMetadataName, StringComparison.Ordinal)
                && attr.ConstructorArguments.Length == 1
                && attr.ConstructorArguments[0].Value is string desc)
            {
                return desc;
            }
        }

        return null;
    }

    internal static string ToDotLowerCase(string identifier)
    {
        StringBuilder sb = new(identifier.Length + 4);
        for (int i = 0; i < identifier.Length; i++)
        {
            char c = identifier[i];
            if (c == '_')
            {
                if (sb.Length > 0 && sb[sb.Length - 1] != '.')
                {
                    sb.Append('.');
                }

                continue;
            }

            if (char.IsUpper(c))
            {
                if (i > 0 && sb.Length > 0 && sb[sb.Length - 1] != '.')
                {
                    char prev = identifier[i - 1];
                    bool nextIsLower = i + 1 < identifier.Length && char.IsLower(identifier[i + 1]);
                    if (char.IsLower(prev) || char.IsDigit(prev) || (char.IsUpper(prev) && nextIsLower))
                    {
                        sb.Append('.');
                    }
                }

                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static bool ValidateKey(string key, bool isRole, out string error)
    {
        if (string.IsNullOrWhiteSpace(key) || !string.Equals(key, key.Trim(), StringComparison.Ordinal))
        {
            error = "Key must not be blank or have leading/trailing whitespace.";
            return false;
        }

        int maxLength = isRole ? 64 : 128;
        if (key.Length > maxLength)
        {
            error = $"Key must be at most {maxLength} characters.";
            return false;
        }

        if (isRole)
        {
            if (!IsAsciiAlphaNumeric(key[0]))
            {
                error = "Role key must start with an ASCII letter or digit.";
                return false;
            }

            for (int i = 0; i < key.Length; i++)
            {
                char c = key[i];
                if (!IsAsciiAlphaNumeric(c) && c is not ('.' or '-' or '_'))
                {
                    error = "Role key may contain only ASCII letters, digits, '.', '-', and '_'.";
                    return false;
                }
            }

            error = string.Empty;
            return true;
        }

        if (!IsLowerAlphaNumeric(key[0]))
        {
            error = "Permission key must start with a lowercase ASCII letter or digit.";
            return false;
        }

        bool previousSeparator = false;
        for (int i = 0; i < key.Length; i++)
        {
            char c = key[i];
            if (IsLowerAlphaNumeric(c))
            {
                previousSeparator = false;
                continue;
            }

            if (c is '.' or '-' or '_')
            {
                if (previousSeparator || i == key.Length - 1)
                {
                    error = "Permission key must not end with a separator or contain consecutive separators.";
                    return false;
                }

                previousSeparator = true;
                continue;
            }

            error = "Permission key may contain only lowercase ASCII letters, digits, '.', '-', and '_'.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool IsLowerAlphaNumeric(char c) =>
        (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');

    private static bool IsAsciiAlphaNumeric(char c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');
}

internal sealed class PermissionEnumExtractionResult(
    PermissionEnumModel? model,
    IReadOnlyList<PermissionDiagnosticInfo> diagnostics)
{
    public PermissionEnumModel? Model { get; } = model;

    public IReadOnlyList<PermissionDiagnosticInfo> Diagnostics { get; } = diagnostics;
}

internal sealed class PermissionEnumModel(
    string enumName,
    string generatedClassName,
    string? ns,
    string accessibility,
    bool isRole,
    IReadOnlyList<PermissionMemberModel> members)
{
    public string EnumName { get; } = enumName;

    public string GeneratedClassName { get; } = generatedClassName;

    public string? Namespace { get; } = ns;

    public string Accessibility { get; } = accessibility;

    public bool IsRole { get; } = isRole;

    public IReadOnlyList<PermissionMemberModel> Members { get; } = members;

    public string FullTypeKey => string.IsNullOrEmpty(Namespace) ? EnumName : $"{Namespace}.{EnumName}";

    public string HintPrefix => FullTypeKey.Replace('.', '_');
}

internal sealed class PermissionMemberModel(string memberName, string key, string? description)
{
    public string MemberName { get; } = memberName;

    public string Key { get; } = key;

    public string? Description { get; } = description;
}

internal sealed class PermissionDiagnosticInfo(string enumName, string reason, PropLocationInfo location)
{
    public string EnumName { get; } = enumName;

    public string Reason { get; } = reason;

    public PropLocationInfo Location { get; } = location;
}
