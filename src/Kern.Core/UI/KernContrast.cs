using System.Globalization;
using System.Text.RegularExpressions;

namespace Kern.Core.UI;

/// <summary>
/// WCAG Level AA contrast verification for <see cref="KernThemeTokens"/>.
/// Enforces 4.5:1 for text pairs and 3.0:1 for interactive borders and focus indicators.
/// </summary>
public static partial class KernContrast
{
    private static readonly (string FrontName, Func<KernThemeTokens, KernColorValue?> Front, string BackName, Func<KernThemeTokens, KernColorValue?> Back, double MinRatio)[] _pairs =
    [
        ("ink", static t => t.Ink, "bg", static t => t.Bg, 4.5),
        ("ink", static t => t.Ink, "surface", static t => t.Surface, 4.5),
        ("ink", static t => t.Ink, "surface_subtle", static t => t.SurfaceSubtle, 4.5),
        ("ink_muted", static t => t.InkMuted, "bg", static t => t.Bg, 4.5),
        ("ink_muted", static t => t.InkMuted, "surface", static t => t.Surface, 4.5),
        ("ink_muted", static t => t.InkMuted, "surface_subtle", static t => t.SurfaceSubtle, 4.5),
        ("accent", static t => t.Accent, "bg", static t => t.Bg, 4.5),
        ("accent", static t => t.Accent, "surface", static t => t.Surface, 4.5),
        ("on_accent", static t => t.OnAccent, "accent", static t => t.Accent, 4.5),
        ("on_danger", static t => t.OnDanger, "danger", static t => t.Danger, 4.5),
        ("danger", static t => t.Danger, "bg", static t => t.Bg, 4.5),
        ("danger", static t => t.Danger, "surface", static t => t.Surface, 4.5),
        ("danger", static t => t.Danger, "danger_surface", static t => t.DangerSurface, 4.5),
        ("success", static t => t.Success, "success_surface", static t => t.SuccessSurface, 4.5),
        ("warning", static t => t.Warning, "warning_surface", static t => t.WarningSurface, 4.5),
        ("accent", static t => t.Accent, "accent_surface", static t => t.AccentSurface, 4.5),
        ("field_border", static t => t.FieldBorder, "surface", static t => t.Surface, 3.0),
    ];

    public static double Ratio(string firstHex, string secondHex)
    {
        ArgumentNullException.ThrowIfNull(firstHex);
        ArgumentNullException.ThrowIfNull(secondHex);

        if (!HexColorRegex().IsMatch(firstHex))
        {
            throw new ArgumentException($"Contrast ratio requires #rgb or #rrggbb color, got '{firstHex}'.", nameof(firstHex));
        }

        if (!HexColorRegex().IsMatch(secondHex))
        {
            throw new ArgumentException($"Contrast ratio requires #rgb or #rrggbb color, got '{secondHex}'.", nameof(secondHex));
        }

        double l1 = Luminance(firstHex);
        double l2 = Luminance(secondHex);
        double lighter = Math.Max(l1, l2);
        double darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    public static string? HexColor(KernColorValue? value, string mode)
    {
        string? resolved = value?.ResolveForMode(mode);
        return resolved is not null && HexColorRegex().IsMatch(resolved) ? resolved : null;
    }

    /// <summary>
    /// Returns human-readable descriptions of every hex token pair in <paramref name="tokens"/>
    /// that falls below WCAG Level AA contrast thresholds.
    /// </summary>
    public static IReadOnlyList<string> FindProblems(KernThemeTokens tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);

        List<string> problems = [];
        string[] modes = tokens.ColorScheme.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (string mode in modes)
        {
            foreach ((string frontName, Func<KernThemeTokens, KernColorValue?> frontGetter, string backName, Func<KernThemeTokens, KernColorValue?> backGetter, double minRatio) in _pairs)
            {
                string? first = HexColor(frontGetter(tokens), mode);
                string? second = HexColor(backGetter(tokens), mode);
                if (first is null || second is null)
                {
                    continue;
                }

                double ratio = Ratio(first, second);
                if (ratio < minRatio)
                {
                    problems.Add(string.Create(
                        CultureInfo.InvariantCulture,
                        $"{frontName} ({first}) on {backName} ({second}) has a contrast of {ratio:0.00}:1 in {mode} mode, and needs {minRatio:G}:1"));
                }
            }
        }

        return problems;
    }

    private static double Luminance(string hex)
    {
        ReadOnlySpan<char> digits = hex.AsSpan(1);
        int r, g, b;
        if (digits.Length == 3)
        {
            r = int.Parse(digits.Slice(0, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture) * 17;
            g = int.Parse(digits.Slice(1, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture) * 17;
            b = int.Parse(digits.Slice(2, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture) * 17;
        }
        else
        {
            r = int.Parse(digits.Slice(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            g = int.Parse(digits.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            b = int.Parse(digits.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }

        return (0.2126 * Linearize(r / 255.0))
             + (0.7152 * Linearize(g / 255.0))
             + (0.0722 * Linearize(b / 255.0));
    }

    private static double Linearize(double channel) =>
        channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);

    [GeneratedRegex(@"^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{6})$")]
    private static partial Regex HexColorRegex();
}
