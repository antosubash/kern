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
/// Incremental Roslyn source generator that emits <c>All</c> registration collections and strict
/// TypeScript interfaces for public settings from <c>[Kern.Core.Settings.KernSettings]</c> classes.
/// </summary>
[Generator]
public sealed class KernSettingsGenerator : IIncrementalGenerator
{
    internal const string KernSettingsAttributeMetadataName = "Kern.Core.Settings.KernSettingsAttribute";
    private const string _settingKeyInterfaceMetadataName = "Kern.Core.Settings.ISettingKey";
    private const string _globalKeyPrefix = "Kern.Core.Settings.GlobalSettingKey`1";
    private const string _userKeyPrefix = "Kern.Core.Settings.UserSettingKey`1";

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<SettingsClassExtractionResult> classes = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                KernSettingsAttributeMetadataName,
                predicate: static (node, _) => node is ClassDeclarationSyntax,
                transform: static (ctx, ct) => ExtractSettingsClass(ctx, ct))
            .Where(static result => result is not null)!;

        context.RegisterSourceOutput(classes.Collect(), static (spc, results) => EmitOutput(spc, results));
    }

    private static SettingsClassExtractionResult? ExtractSettingsClass(
        GeneratorAttributeSyntaxContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (context.TargetSymbol is not INamedTypeSymbol classSymbol
            || context.TargetNode is not ClassDeclarationSyntax classSyntax)
        {
            return null;
        }

        List<SettingsDiagnosticInfo> diagnostics = [];
        Location classLocation = classSymbol.Locations.Length > 0 ? classSymbol.Locations[0] : Location.None;
        string className = classSymbol.Name;

        bool isPartial = false;
        foreach (SyntaxToken modifier in classSyntax.Modifiers)
        {
            if (modifier.IsKind(SyntaxKind.PartialKeyword))
            {
                isPartial = true;
                break;
            }
        }

        if (!isPartial)
        {
            diagnostics.Add(new SettingsDiagnosticInfo(
                className,
                "Class must be declared 'partial' so Kern.Generators can emit 'All'.",
                PropLocationInfo.FromLocation(classLocation)));
            return new SettingsClassExtractionResult(null, diagnostics);
        }

        string? ns = classSymbol.ContainingNamespace.IsGlobalNamespace
            ? null
            : classSymbol.ContainingNamespace.ToDisplayString();
        string accessibility = classSymbol.DeclaredAccessibility == Accessibility.Public ? "public" : "internal";
        bool isStatic = classSymbol.IsStatic;

        List<string> memberNames = [];
        List<PublicSettingTsField> publicFields = [];
        HashSet<string> knownPropTypeNames = new(StringComparer.Ordinal);
        bool usesPaginated = false;
        bool usesCursorPage = false;
        bool usesSearchHit = false;

        foreach (ISymbol member in classSymbol.GetMembers())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!member.IsStatic || member.DeclaredAccessibility != Accessibility.Public)
            {
                continue;
            }

            ITypeSymbol? memberType = member switch
            {
                IFieldSymbol field => field.Type,
                IPropertySymbol prop => prop.Type,
                _ => null,
            };

            if (memberType is null || !ImplementsSettingKey(memberType))
            {
                continue;
            }

            memberNames.Add(member.Name);

            if (member is IFieldSymbol fieldSymbol
                && memberType is INamedTypeSymbol namedType
                && namedType.IsGenericType
                && IsNonSecretGenericKey(namedType)
                && HasPublicTrueArgument(fieldSymbol, cancellationToken))
            {
                ITypeSymbol valueType = namedType.TypeArguments[0];
                if (!TypeScriptTypeMapper.TryMap(valueType, knownPropTypeNames, out string tsType, ref usesPaginated, ref usesCursorPage, ref usesSearchHit))
                {
                    Location memberLocation = member.Locations.Length > 0 ? member.Locations[0] : classLocation;
                    diagnostics.Add(new SettingsDiagnosticInfo(
                        className,
                        $"Public setting '{member.Name}' has unsupported TypeScript type '{valueType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)}'.",
                        PropLocationInfo.FromLocation(memberLocation)));
                    continue;
                }

                string wireKey = KernPermissionsGenerator.ToDotLowerCase(member.Name);
                publicFields.Add(new PublicSettingTsField(wireKey, tsType));
            }
        }

        if (memberNames.Count == 0 && diagnostics.Count == 0)
        {
            diagnostics.Add(new SettingsDiagnosticInfo(
                className,
                "Class must declare at least one public static strongly-typed setting key.",
                PropLocationInfo.FromLocation(classLocation)));
            return new SettingsClassExtractionResult(null, diagnostics);
        }

        SettingsClassModel model = new(className, ns, accessibility, isStatic, memberNames, publicFields);
        return new SettingsClassExtractionResult(model, diagnostics);
    }

    private static void EmitOutput(
        SourceProductionContext context,
        ImmutableArray<SettingsClassExtractionResult> results)
    {
        List<SettingsClassModel> validModels = [];

        foreach (SettingsClassExtractionResult result in results)
        {
            for (int i = 0; i < result.Diagnostics.Count; i++)
            {
                SettingsDiagnosticInfo info = result.Diagnostics[i];
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.InvalidKernSettingsDeclaration,
                    info.Location.ToLocation(),
                    info.TypeName,
                    info.Reason));
            }

            if (result.Model is not null && result.Diagnostics.Count == 0)
            {
                validModels.Add(result.Model);
            }
        }

        validModels.Sort(static (a, b) => string.CompareOrdinal(a.FullTypeKey, b.FullTypeKey));

        List<SettingsClassModel> withPublicFields = [];
        foreach (SettingsClassModel model in validModels)
        {
            string source = GeneratePartialRegistry(model);
            context.AddSource($"{model.HintPrefix}.Settings.g.cs", SourceText.From(source, Encoding.UTF8));

            if (model.PublicFields.Count > 0)
            {
                withPublicFields.Add(model);
            }
        }

        if (withPublicFields.Count > 0)
        {
            string tsSource = GenerateTypeScriptSettingsSource(withPublicFields);
            context.AddSource("KernGeneratedTypeScriptSettings.g.cs", SourceText.From(tsSource, Encoding.UTF8));
        }
    }

    private static string GeneratePartialRegistry(SettingsClassModel model)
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

        sb.Append(model.Accessibility)
          .Append(model.IsStatic ? " static partial class " : " partial class ")
          .AppendLine(model.ClassName);
        sb.AppendLine("{");
        sb.AppendLine("    public static global::System.Collections.Generic.IReadOnlyList<global::Kern.Core.Settings.ISettingKey> All { get; } =");
        sb.AppendLine("    [");
        foreach (string memberName in model.MemberNames)
        {
            sb.Append("        ").Append(memberName).AppendLine(",");
        }

        sb.AppendLine("    ];");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string GenerateTypeScriptSettingsSource(List<SettingsClassModel> models)
    {
        StringBuilder ts = new();
        ts.AppendLine("// Auto-generated by Kern.Generators. Do not edit manually.");
        ts.AppendLine();

        for (int i = 0; i < models.Count; i++)
        {
            SettingsClassModel model = models[i];
            if (i > 0)
            {
                ts.AppendLine();
            }

            ts.Append("export interface ").Append(model.ClassName).AppendLine("Public {");
            foreach (PublicSettingTsField field in model.PublicFields)
            {
                ts.Append("  readonly \"")
                  .Append(field.Key)
                  .Append("\": ")
                  .Append(field.TypeScriptType)
                  .AppendLine(";");
            }

            ts.AppendLine("}");
        }

        StringBuilder cs = new();
        cs.AppendLine("// <auto-generated/>");
        cs.AppendLine("#nullable enable");
        cs.AppendLine();
        cs.AppendLine("namespace Kern.Generated;");
        cs.AppendLine();
        cs.AppendLine("public static class KernGeneratedTypeScriptSettings");
        cs.AppendLine("{");
        cs.Append("    public const string Content = ")
          .Append(SymbolDisplay.FormatLiteral(ts.ToString(), quote: true))
          .AppendLine(";");
        cs.AppendLine("}");
        return cs.ToString();
    }

    private static bool ImplementsSettingKey(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol named
            && string.Equals(TypeScriptTypeMapper.GetFullMetadataName(named), _settingKeyInterfaceMetadataName, StringComparison.Ordinal))
        {
            return true;
        }

        foreach (INamedTypeSymbol iface in type.AllInterfaces)
        {
            if (string.Equals(TypeScriptTypeMapper.GetFullMetadataName(iface), _settingKeyInterfaceMetadataName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsNonSecretGenericKey(INamedTypeSymbol type)
    {
        string metadataName = TypeScriptTypeMapper.GetFullMetadataName(type.OriginalDefinition);
        return string.Equals(metadataName, _globalKeyPrefix, StringComparison.Ordinal)
            || string.Equals(metadataName, _userKeyPrefix, StringComparison.Ordinal);
    }

    private static bool HasPublicTrueArgument(IFieldSymbol field, CancellationToken cancellationToken)
    {
        foreach (SyntaxReference syntaxRef in field.DeclaringSyntaxReferences)
        {
            if (syntaxRef.GetSyntax(cancellationToken) is VariableDeclaratorSyntax declarator
                && declarator.Initializer?.Value is InvocationExpressionSyntax invocation)
            {
                foreach (ArgumentSyntax arg in invocation.ArgumentList.Arguments)
                {
                    if (arg.NameColon is not null
                        && string.Equals(arg.NameColon.Name.Identifier.ValueText, "isPublic", StringComparison.Ordinal)
                        && arg.Expression.IsKind(SyntaxKind.TrueLiteralExpression))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }
}

internal sealed class SettingsClassExtractionResult(
    SettingsClassModel? model,
    IReadOnlyList<SettingsDiagnosticInfo> diagnostics)
{
    public SettingsClassModel? Model { get; } = model;

    public IReadOnlyList<SettingsDiagnosticInfo> Diagnostics { get; } = diagnostics;
}

internal sealed class SettingsClassModel(
    string className,
    string? ns,
    string accessibility,
    bool isStatic,
    IReadOnlyList<string> memberNames,
    IReadOnlyList<PublicSettingTsField> publicFields)
{
    public string ClassName { get; } = className;

    public string? Namespace { get; } = ns;

    public string Accessibility { get; } = accessibility;

    public bool IsStatic { get; } = isStatic;

    public IReadOnlyList<string> MemberNames { get; } = memberNames;

    public IReadOnlyList<PublicSettingTsField> PublicFields { get; } = publicFields;

    public string FullTypeKey => string.IsNullOrEmpty(Namespace) ? ClassName : $"{Namespace}.{ClassName}";

    public string HintPrefix => FullTypeKey.Replace('.', '_');
}

internal sealed class PublicSettingTsField(string key, string typeScriptType)
{
    public string Key { get; } = key;

    public string TypeScriptType { get; } = typeScriptType;
}

internal sealed class SettingsDiagnosticInfo(string typeName, string reason, PropLocationInfo location)
{
    public string TypeName { get; } = typeName;

    public string Reason { get; } = reason;

    public PropLocationInfo Location { get; } = location;
}
