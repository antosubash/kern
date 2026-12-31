using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Kern.Generators;

/// <summary>
/// Roslyn <see cref="IIncrementalGenerator"/> that inspects <c>[KernRoutes]</c> partial classes
/// and emits strongly-typed C# route builders plus strict TypeScript route helpers
/// (<c>KernGeneratedTypeScriptRoutes.Content</c>).
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class KernRoutesGenerator : IIncrementalGenerator
{
    private const string _routesAttributeName = "Kern.Core.Routing.KernRoutesAttribute";
    private const string _routeAttributeName = "Kern.Core.Routing.KernRouteAttribute";
    private const string _tsHintName = "KernGeneratedTypeScriptRoutes.g.cs";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<RouteClassModel?> models = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                _routesAttributeName,
                predicate: static (node, _) => node is ClassDeclarationSyntax,
                transform: static (ctx, _) => Transform(ctx))
            .Where(static m => m is not null);

        context.RegisterSourceOutput(models.Collect(), static (spc, collected) => Execute(spc, collected));
    }

    private static RouteClassModel? Transform(GeneratorAttributeSyntaxContext context)
    {
        if (context.TargetSymbol is not INamedTypeSymbol classSymbol ||
            context.TargetNode is not ClassDeclarationSyntax classSyntax)
        {
            return null;
        }

        List<Diagnostic> diagnostics = [];
        Location classLocation = classSyntax.Identifier.GetLocation();

        if (!classSyntax.Modifiers.Any(static m => m.IsKind(SyntaxKind.PartialKeyword)))
        {
            diagnostics.Add(Diagnostic.Create(
                DiagnosticDescriptors.InvalidKernRoute,
                classLocation,
                classSymbol.Name,
                "Class decorated with [KernRoutes] must be declared 'partial'."));
            return new RouteClassModel(
                GetNamespace(classSymbol),
                classSymbol.Name,
                classSymbol.IsStatic,
                GetAccessibility(classSymbol.DeclaredAccessibility),
                ImmutableArray<RouteEntryModel>.Empty,
                diagnostics.ToImmutableArray());
        }

        List<RouteEntryModel> routes = [];
        HashSet<string> seenNames = new(StringComparer.Ordinal);
        HashSet<string> seenMembers = new(StringComparer.Ordinal);

        foreach (AttributeData attr in classSymbol.GetAttributes())
        {
            if (!string.Equals(attr.AttributeClass?.ToDisplayString(), _routeAttributeName, StringComparison.Ordinal))
            {
                continue;
            }

            Location attrLocation = attr.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? classLocation;
            if (attr.ConstructorArguments.Length < 2 ||
                attr.ConstructorArguments[0].Value is not string name ||
                attr.ConstructorArguments[1].Value is not string pattern)
            {
                diagnostics.Add(Diagnostic.Create(
                    DiagnosticDescriptors.InvalidKernRoute,
                    attrLocation,
                    classSymbol.Name,
                    "[KernRoute] requires non-null name and pattern string literals."));
                continue;
            }

            string method = attr.ConstructorArguments.Length >= 3 && attr.ConstructorArguments[2].Value is string m
                ? m
                : "GET";

            if (!RouteTemplateParser.TryParse(name, pattern, method, out RouteEntryModel? parsed, out string? error))
            {
                diagnostics.Add(Diagnostic.Create(
                    DiagnosticDescriptors.InvalidKernRoute,
                    attrLocation,
                    classSymbol.Name,
                    error!));
                continue;
            }

            if (!seenNames.Add(parsed!.Name))
            {
                diagnostics.Add(Diagnostic.Create(
                    DiagnosticDescriptors.InvalidKernRoute,
                    attrLocation,
                    classSymbol.Name,
                    $"Duplicate route name '{parsed.Name}'."));
                continue;
            }

            if (!seenMembers.Add(parsed.CSharpMemberName))
            {
                diagnostics.Add(Diagnostic.Create(
                    DiagnosticDescriptors.InvalidKernRoute,
                    attrLocation,
                    classSymbol.Name,
                    $"Route name '{parsed.Name}' collides with generated member '{parsed.CSharpMemberName}'."));
                continue;
            }

            routes.Add(parsed);
        }

        return new RouteClassModel(
            GetNamespace(classSymbol),
            classSymbol.Name,
            classSymbol.IsStatic,
            GetAccessibility(classSymbol.DeclaredAccessibility),
            routes.ToImmutableArray(),
            diagnostics.ToImmutableArray());
    }

    private static void Execute(SourceProductionContext context, ImmutableArray<RouteClassModel?> models)
    {
        List<RouteEntryModel> allRoutes = [];
        HashSet<string> globalNames = new(StringComparer.Ordinal);

        foreach (RouteClassModel? model in models)
        {
            if (model is null)
            {
                continue;
            }

            foreach (Diagnostic diag in model.Diagnostics)
            {
                context.ReportDiagnostic(diag);
            }

            if (model.Routes.Length == 0)
            {
                continue;
            }

            EmitCSharpClass(context, model);

            foreach (RouteEntryModel route in model.Routes)
            {
                if (globalNames.Add(route.Name))
                {
                    allRoutes.Add(route);
                }
                else
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.InvalidKernRoute,
                        Location.None,
                        model.ClassName,
                        $"Duplicate route name '{route.Name}' across multiple [KernRoutes] classes."));
                }
            }
        }

        allRoutes.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        EmitTypeScriptHolder(context, allRoutes);
    }

    private static void EmitCSharpClass(SourceProductionContext context, RouteClassModel model)
    {
        StringBuilder sb = new();
        sb.Append("// <auto-generated />\n");
        sb.Append("#nullable enable\n\n");

        if (!string.IsNullOrEmpty(model.Namespace))
        {
            sb.Append("namespace ").Append(model.Namespace).Append(";\n\n");
        }

        sb.Append(model.Accessibility).Append(model.IsStatic ? " static partial class " : " partial class ")
            .Append(model.ClassName).Append('\n');
        sb.Append("{\n");

        foreach (RouteEntryModel route in model.Routes)
        {
            sb.Append("    public const string ")
                .Append(route.CSharpMemberName)
                .Append("Pattern = ")
                .Append(EscapeCSharpString(route.Pattern))
                .Append(";\n\n");

            sb.Append("    public static string ")
                .Append(route.CSharpMemberName)
                .Append('(');

            for (int i = 0; i < route.Parameters.Length; i++)
            {
                if (i > 0)
                {
                    sb.Append(", ");
                }

                RouteParameterModel p = route.Parameters[i];
                sb.Append(p.CSharpType).Append(' ').Append(p.Name);
            }

            sb.Append(")\n    {\n");
            if (route.Parameters.Length == 0)
            {
                sb.Append("        return ").Append(EscapeCSharpString(route.Pattern)).Append(";\n");
            }
            else
            {
                sb.Append("        return string.Concat(");
                for (int i = 0; i < route.Segments.Length; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(", ");
                    }

                    RouteSegmentModel seg = route.Segments[i];
                    if (!seg.IsParameter)
                    {
                        sb.Append(EscapeCSharpString(seg.LiteralOrParamName));
                    }
                    else
                    {
                        RouteParameterModel param = route.Parameters.First(p => p.Name == seg.LiteralOrParamName);
                        if (param.RequiresUriEscape)
                        {
                            sb.Append("global::System.Uri.EscapeDataString(").Append(param.Name).Append(')');
                        }
                        else if (param.CSharpType == "bool")
                        {
                            sb.Append('(').Append(param.Name).Append(" ? \"true\" : \"false\")");
                        }
                        else if (param.CSharpType == "global::System.Guid")
                        {
                            sb.Append(param.Name).Append(".ToString(\"D\")");
                        }
                        else
                        {
                            sb.Append(param.Name).Append(".ToString(global::System.Globalization.CultureInfo.InvariantCulture)");
                        }
                    }
                }

                sb.Append(");\n");
            }

            sb.Append("    }\n\n");
        }

        sb.Append("    public static global::System.Collections.Generic.IReadOnlyList<global::Kern.Core.Routing.KernDeclaredRoute> All { get; } =\n");
        sb.Append("    [\n");
        foreach (RouteEntryModel route in model.Routes)
        {
            sb.Append("        new global::Kern.Core.Routing.KernDeclaredRoute(")
                .Append(EscapeCSharpString(route.Name)).Append(", ")
                .Append(EscapeCSharpString(route.MethodUpper)).Append(", ")
                .Append(EscapeCSharpString(route.Pattern)).Append("),\n");
        }

        sb.Append("    ];\n");
        sb.Append("}\n");

        string hintName = string.IsNullOrEmpty(model.Namespace)
            ? $"{model.ClassName}.Routes.g.cs"
            : $"{model.Namespace}.{model.ClassName}.Routes.g.cs";

        context.AddSource(hintName, sb.ToString());
    }

    private static void EmitTypeScriptHolder(SourceProductionContext context, List<RouteEntryModel> routes)
    {
        StringBuilder ts = new();
        ts.Append("// Auto-generated by Kern.Generators from [KernRoutes] declarations. Do not edit by hand.\n");
        ts.Append("export type KernHttpMethod = \"get\" | \"post\" | \"put\" | \"patch\" | \"delete\" | \"head\" | \"options\";\n\n");
        ts.Append("export interface KernRouteCall<TMethod extends KernHttpMethod = KernHttpMethod> {\n");
        ts.Append("  readonly url: string;\n");
        ts.Append("  readonly method: TMethod;\n");
        ts.Append("}\n\n");
        ts.Append("export const routes = {\n");

        foreach (RouteEntryModel route in routes)
        {
            ts.Append("  ").Append(route.TypeScriptMemberName).Append(": (");
            for (int i = 0; i < route.Parameters.Length; i++)
            {
                if (i > 0)
                {
                    ts.Append(", ");
                }

                RouteParameterModel p = route.Parameters[i];
                ts.Append(p.Name).Append(": ").Append(p.TypeScriptType);
            }

            ts.Append("): KernRouteCall<\"").Append(route.MethodLower).Append("\"> => ({\n");
            ts.Append("    url: ");
            if (route.Parameters.Length == 0)
            {
                ts.Append('"').Append(route.Pattern).Append('"');
            }
            else
            {
                ts.Append('`');
                foreach (RouteSegmentModel seg in route.Segments)
                {
                    if (!seg.IsParameter)
                    {
                        ts.Append(seg.LiteralOrParamName);
                    }
                    else
                    {
                        RouteParameterModel param = route.Parameters.First(p => p.Name == seg.LiteralOrParamName);
                        ts.Append("${");
                        if (param.RequiresUriEscape)
                        {
                            ts.Append("encodeURIComponent(").Append(param.Name).Append(')');
                        }
                        else
                        {
                            ts.Append(param.Name);
                        }

                        ts.Append('}');
                    }
                }

                ts.Append('`');
            }

            ts.Append(",\n    method: \"").Append(route.MethodLower).Append("\",\n  }),\n");
        }

        ts.Append("} as const;\n");

        StringBuilder cs = new();
        cs.Append("// <auto-generated />\n");
        cs.Append("#nullable enable\n\n");
        cs.Append("namespace Kern.Generators;\n\n");
        cs.Append("internal static class KernGeneratedTypeScriptRoutes\n");
        cs.Append("{\n");
        cs.Append("    public const string Content = ").Append(EscapeCSharpString(ts.ToString())).Append(";\n\n");
        cs.Append("    public static global::System.Collections.Generic.IReadOnlyList<string> RouteNames { get; } =\n");
        cs.Append("    [\n");
        foreach (RouteEntryModel route in routes)
        {
            cs.Append("        ").Append(EscapeCSharpString(route.Name)).Append(",\n");
        }

        cs.Append("    ];\n");
        cs.Append("}\n");

        context.AddSource(_tsHintName, cs.ToString());
    }

    private static string GetNamespace(INamedTypeSymbol symbol) =>
        symbol.ContainingNamespace is { IsGlobalNamespace: false } ns
            ? ns.ToDisplayString()
            : string.Empty;

    private static string GetAccessibility(Accessibility accessibility) => accessibility switch
    {
        Accessibility.Public => "public",
        Accessibility.Internal => "internal",
        _ => "internal",
    };

    private static string EscapeCSharpString(string value)
    {
        StringBuilder sb = new(value.Length + 2);
        sb.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(c); break;
            }
        }

        sb.Append('"');
        return sb.ToString();
    }
}
