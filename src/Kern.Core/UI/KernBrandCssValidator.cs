using System.Text.RegularExpressions;

namespace Kern.Core.UI;

/// <summary>
/// Strict CSS grammar validators for <see cref="KernThemeTokens"/> and <see cref="KernBrand"/>
/// so user-supplied brand tokens cannot inject arbitrary CSS rules or unsafe URLs.
/// </summary>
public static partial class KernBrandCssValidator
{
    private static readonly HashSet<string> _allowedColorFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "rgb",
        "rgba",
        "hsl",
        "hsla",
        "hwb",
        "lab",
        "lch",
        "oklab",
        "oklch",
        "color",
        "color-mix",
        "light-dark",
    };

    private static readonly HashSet<string> _validColorSchemes = new(StringComparer.Ordinal)
    {
        "light dark",
        "light",
        "dark",
    };

    private static readonly string[] _forbiddenCssSubstrings = ["/*", "*/", "</", "@", "\\", ";", "{", "}"];

    public static string ValidateColor(string value, string fieldName)
    {
        string cleaned = CheckBaseCss(value, fieldName, maxLength: 128);
        if (!SafeColorRegex().IsMatch(cleaned))
        {
            throw new ArgumentException($"Invalid CSS color for {fieldName}: '{cleaned}'.", fieldName);
        }

        CheckBalancedParens(cleaned, fieldName);

        foreach (Match match in ColorFunctionRegex().Matches(cleaned))
        {
            string functionName = match.Groups[1].Value;
            if (!_allowedColorFunctions.Contains(functionName))
            {
                throw new ArgumentException(
                    $"Disallowed CSS function '{functionName}' in {fieldName}: '{cleaned}'.",
                    fieldName);
            }
        }

        return cleaned;
    }

    public static string ValidateRadius(string value, string fieldName = "radius")
    {
        string cleaned = CheckBaseCss(value, fieldName, maxLength: 32);
        if (!SafeRadiusRegex().IsMatch(cleaned))
        {
            throw new ArgumentException($"Invalid CSS length for {fieldName}: '{cleaned}'.", fieldName);
        }

        return cleaned;
    }

    public static string ValidateFontStack(string value, string fieldName)
    {
        string cleaned = CheckBaseCss(value, fieldName, maxLength: 256);
        if (!SafeFontRegex().IsMatch(cleaned))
        {
            throw new ArgumentException($"Invalid CSS font stack for {fieldName}: '{cleaned}'.", fieldName);
        }

        CheckBalancedQuotes(cleaned, fieldName);
        return cleaned;
    }

    public static string ValidateColorScheme(string value, string fieldName = "colorScheme")
    {
        ArgumentNullException.ThrowIfNull(value, fieldName);
        if (!_validColorSchemes.Contains(value))
        {
            throw new ArgumentException(
                $"Unsupported color scheme '{value}'. Use one of: 'light dark', 'light', 'dark'.",
                fieldName);
        }

        return value;
    }

    public static string? ValidateOptionalAssetPath(string? value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string cleaned = value.Trim();
        if (cleaned.Length > 512)
        {
            throw new ArgumentException($"{fieldName} exceeds maximum length of 512 characters.", fieldName);
        }

        if (ControlCharRegex().IsMatch(cleaned))
        {
            throw new ArgumentException($"{fieldName} must not contain control characters.", fieldName);
        }

        if (cleaned[0] == '/' && !cleaned.StartsWith("//", StringComparison.Ordinal))
        {
            return cleaned;
        }

        if (Uri.TryCreate(cleaned, UriKind.Absolute, out Uri? uri)
            && (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
        {
            return cleaned;
        }

        throw new ArgumentException(
            $"{fieldName} must be an app-relative path ('/...') or an http/https URL.",
            fieldName);
    }

    private static string CheckBaseCss(string value, string fieldName, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(value, fieldName);
        if (ControlCharRegex().IsMatch(value))
        {
            throw new ArgumentException($"{fieldName} must not contain control characters or newlines.", fieldName);
        }

        string cleaned = value.Trim();
        if (cleaned.Length == 0)
        {
            throw new ArgumentException($"{fieldName} must not be empty.", fieldName);
        }

        if (cleaned.Length > maxLength)
        {
            throw new ArgumentException($"{fieldName} exceeds maximum length of {maxLength} characters.", fieldName);
        }

        foreach (string forbidden in _forbiddenCssSubstrings)
        {
            if (cleaned.Contains(forbidden, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"{fieldName} contains disallowed CSS syntax '{forbidden}': '{cleaned}'.",
                    fieldName);
            }
        }

        return cleaned;
    }

    private static void CheckBalancedParens(string value, string fieldName)
    {
        int depth = 0;
        foreach (char ch in value)
        {
            if (ch == '(')
            {
                depth++;
            }
            else if (ch == ')')
            {
                depth--;
                if (depth < 0)
                {
                    throw new ArgumentException($"Unbalanced parentheses in {fieldName}: '{value}'.", fieldName);
                }
            }
        }

        if (depth != 0)
        {
            throw new ArgumentException($"Unbalanced parentheses in {fieldName}: '{value}'.", fieldName);
        }
    }

    private static void CheckBalancedQuotes(string value, string fieldName)
    {
        char? openQuote = null;
        foreach (char ch in value)
        {
            if (ch is '"' or '\'')
            {
                if (openQuote is null)
                {
                    openQuote = ch;
                }
                else if (openQuote == ch)
                {
                    openQuote = null;
                }
            }
        }

        if (openQuote is not null)
        {
            throw new ArgumentException($"Unbalanced quotes in {fieldName}: '{value}'.", fieldName);
        }
    }

    [GeneratedRegex(@"[\x00-\x1F\x7F]")]
    private static partial Regex ControlCharRegex();

    [GeneratedRegex(@"^[0-9a-zA-Z#(),.%\s/+-]+$")]
    private static partial Regex SafeColorRegex();

    [GeneratedRegex(@"([a-zA-Z][a-zA-Z0-9-]*)\s*\(")]
    private static partial Regex ColorFunctionRegex();

    [GeneratedRegex(@"^(?:0|[0-9]+(?:\.[0-9]+)?(?:px|rem|em|%|ch|vw|vh|dvh|vmin|vmax))$")]
    private static partial Regex SafeRadiusRegex();

    [GeneratedRegex(@"^[0-9a-zA-Z\s,\-_""'.]+$")]
    private static partial Regex SafeFontRegex();
}
