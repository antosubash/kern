using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Kern.Generators;

internal sealed class RouteParameterModel(
    string name,
    string csharpType,
    string typeScriptType,
    bool requiresUriEscape)
{
    public string Name { get; } = name;
    public string CSharpType { get; } = csharpType;
    public string TypeScriptType { get; } = typeScriptType;
    public bool RequiresUriEscape { get; } = requiresUriEscape;
}

internal sealed class RouteSegmentModel(
    bool isParameter,
    string literalOrParamName)
{
    public bool IsParameter { get; } = isParameter;
    public string LiteralOrParamName { get; } = literalOrParamName;
}

internal sealed class RouteEntryModel(
    string name,
    string csharpMemberName,
    string typeScriptMemberName,
    string methodUpper,
    string methodLower,
    string pattern,
    ImmutableArray<RouteParameterModel> parameters,
    ImmutableArray<RouteSegmentModel> segments)
{
    public string Name { get; } = name;
    public string CSharpMemberName { get; } = csharpMemberName;
    public string TypeScriptMemberName { get; } = typeScriptMemberName;
    public string MethodUpper { get; } = methodUpper;
    public string MethodLower { get; } = methodLower;
    public string Pattern { get; } = pattern;
    public ImmutableArray<RouteParameterModel> Parameters { get; } = parameters;
    public ImmutableArray<RouteSegmentModel> Segments { get; } = segments;
}

internal sealed class RouteClassModel(
    string @namespace,
    string className,
    bool isStatic,
    string accessibility,
    ImmutableArray<RouteEntryModel> routes,
    ImmutableArray<Diagnostic> diagnostics)
{
    public string Namespace { get; } = @namespace;
    public string ClassName { get; } = className;
    public bool IsStatic { get; } = isStatic;
    public string Accessibility { get; } = accessibility;
    public ImmutableArray<RouteEntryModel> Routes { get; } = routes;
    public ImmutableArray<Diagnostic> Diagnostics { get; } = diagnostics;
}

internal static class RouteTemplateParser
{
    private static readonly HashSet<string> _allowedMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "GET",
        "POST",
        "PUT",
        "PATCH",
        "DELETE",
        "HEAD",
        "OPTIONS",
    };

    public static bool TryParse(
        string name,
        string pattern,
        string method,
        out RouteEntryModel? entry,
        out string? error)
    {
        entry = null;
        error = null;

        if (!IsValidRouteName(name))
        {
            error = $"Route name '{name}' must be lowercase ASCII starting with a letter and using only letters, digits, '.', '_', or '-'.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(method) || !_allowedMethods.Contains(method))
        {
            error = $"Route '{name}' has unsupported HTTP method '{method}'. Expected GET, POST, PUT, PATCH, DELETE, HEAD, or OPTIONS.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(pattern) || pattern[0] != '/')
        {
            error = $"Route '{name}' pattern '{pattern}' must start with '/'.";
            return false;
        }

        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                error = $"Route '{name}' pattern '{pattern}' must not contain whitespace or control characters.";
                return false;
            }
        }

        List<RouteParameterModel> parameters = [];
        List<RouteSegmentModel> segments = [];
        HashSet<string> seenParams = new(StringComparer.Ordinal);
        StringBuilder literal = new();

        int index = 0;
        while (index < pattern.Length)
        {
            char c = pattern[index];
            if (c == '{')
            {
                if (literal.Length > 0)
                {
                    segments.Add(new RouteSegmentModel(false, literal.ToString()));
                    literal.Clear();
                }

                int close = pattern.IndexOf('}', index + 1);
                if (close < 0)
                {
                    error = $"Route '{name}' pattern '{pattern}' has an unclosed '{{'.";
                    return false;
                }

                string token = pattern.Substring(index + 1, close - index - 1);
                if (!TryParseParameter(name, token, out RouteParameterModel? param, out error))
                {
                    return false;
                }

                if (!seenParams.Add(param!.Name))
                {
                    error = $"Route '{name}' pattern '{pattern}' declares duplicate parameter '{param.Name}'.";
                    return false;
                }

                parameters.Add(param);
                segments.Add(new RouteSegmentModel(true, param.Name));
                index = close + 1;
            }
            else if (c == '}')
            {
                error = $"Route '{name}' pattern '{pattern}' has an unmatched '}}'.";
                return false;
            }
            else
            {
                literal.Append(c);
                index++;
            }
        }

        if (literal.Length > 0)
        {
            segments.Add(new RouteSegmentModel(false, literal.ToString()));
        }

        string csharpName = ToPascalCase(name);
        string tsName = ToCamelCase(name);
        string methodUpper = method.ToUpperInvariant();
        string methodLower = methodUpper switch
        {
            "GET" => "get",
            "POST" => "post",
            "PUT" => "put",
            "PATCH" => "patch",
            "DELETE" => "delete",
            "HEAD" => "head",
            "OPTIONS" => "options",
            _ => "get",
        };

        entry = new RouteEntryModel(
            name,
            csharpName,
            tsName,
            methodUpper,
            methodLower,
            pattern,
            parameters.ToImmutableArray(),
            segments.ToImmutableArray());
        return true;
    }

    private static bool TryParseParameter(
        string routeName,
        string token,
        out RouteParameterModel? parameter,
        out string? error)
    {
        parameter = null;
        error = null;

        if (string.IsNullOrWhiteSpace(token) || token.Contains("{", StringComparison.Ordinal))
        {
            error = $"Route '{routeName}' has an empty or malformed parameter token '{{{token}}}'.";
            return false;
        }

        string paramName;
        string? constraint = null;
        int colon = token.IndexOf(':');
        if (colon >= 0)
        {
            paramName = token.Substring(0, colon);
            constraint = token.Substring(colon + 1);
        }
        else
        {
            paramName = token;
        }

        if (!IsValidParamName(paramName))
        {
            error = $"Route '{routeName}' has invalid parameter name '{paramName}'.";
            return false;
        }

        string csharpType;
        string tsType;
        bool escape;

        switch (constraint)
        {
            case null:
            case "":
            case "string":
            case "alpha":
                csharpType = "string";
                tsType = "string";
                escape = true;
                break;
            case "int":
                csharpType = "int";
                tsType = "number";
                escape = false;
                break;
            case "long":
                csharpType = "long";
                tsType = "number";
                escape = false;
                break;
            case "guid":
                csharpType = "global::System.Guid";
                tsType = "string";
                escape = false;
                break;
            case "bool":
                csharpType = "bool";
                tsType = "boolean";
                escape = false;
                break;
            default:
                error = $"Route '{routeName}' parameter '{paramName}' uses unsupported constraint '{constraint}'. Supported constraints: int, long, guid, bool, alpha, string.";
                return false;
        }

        parameter = new RouteParameterModel(paramName, csharpType, tsType, escape);
        return true;
    }

    private static bool IsValidRouteName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128)
        {
            return false;
        }

        if (name[0] is < 'a' or > 'z')
        {
            return false;
        }

        for (int i = 1; i < name.Length; i++)
        {
            char c = name[i];
            bool ok = (c is >= 'a' and <= 'z') || (c is >= '0' and <= '9') || c is '.' or '_' or '-';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidParamName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        char first = name[0];
        if (!((first is >= 'a' and <= 'z') || (first is >= 'A' and <= 'Z') || first == '_'))
        {
            return false;
        }

        for (int i = 1; i < name.Length; i++)
        {
            char c = name[i];
            bool ok = (c is >= 'a' and <= 'z') || (c is >= 'A' and <= 'Z') || (c is >= '0' and <= '9') || c == '_';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private static string ToPascalCase(string name)
    {
        StringBuilder sb = new(name.Length);
        bool upperNext = true;
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (c is '.' or '_' or '-')
            {
                upperNext = true;
                continue;
            }

            sb.Append(upperNext ? char.ToUpperInvariant(c) : c);
            upperNext = false;
        }

        return sb.ToString();
    }

    private static string ToCamelCase(string name)
    {
        string pascal = ToPascalCase(name);
        if (pascal.Length == 0)
        {
            return pascal;
        }

        return char.ToLowerInvariant(pascal[0]) + pascal.Substring(1);
    }
}
