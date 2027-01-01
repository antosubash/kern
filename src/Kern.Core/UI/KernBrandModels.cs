namespace Kern.Core.UI;

/// <summary>
/// Adaptive light and dark CSS color pair emitted via CSS <c>light-dark()</c>.
/// </summary>
public sealed record KernColorPair
{
    public KernColorPair(string light, string dark)
    {
        Light = KernBrandCssValidator.ValidateColor(light, nameof(light));
        Dark = KernBrandCssValidator.ValidateColor(dark, nameof(dark));
    }

    public string Light { get; }

    public string Dark { get; }

    public string ToCss() => $"light-dark({Light}, {Dark})";
}

/// <summary>
/// A CSS color value expressed either as a single CSS color or an adaptive <see cref="KernColorPair"/>.
/// </summary>
public sealed record KernColorValue
{
    private KernColorValue(string? value, KernColorPair? pair)
    {
        Value = value;
        Pair = pair;
    }

    public string? Value { get; }

    public KernColorPair? Pair { get; }

    public static KernColorValue FromColor(string color, string fieldName = "color") =>
        new(KernBrandCssValidator.ValidateColor(color, fieldName), pair: null);

    public static KernColorValue FromPair(string light, string dark) =>
        new(value: null, new KernColorPair(light, dark));

    public static KernColorValue FromPair(KernColorPair pair)
    {
        ArgumentNullException.ThrowIfNull(pair);
        return new KernColorValue(value: null, pair);
    }

    public string? ResolveForMode(string mode)
    {
        if (Value is not null)
        {
            return Value;
        }

        if (Pair is null)
        {
            return null;
        }

        return string.Equals(mode, "dark", StringComparison.OrdinalIgnoreCase)
            ? Pair.Dark
            : Pair.Light;
    }

    public string ToCss() => Pair is not null ? Pair.ToCss() : Value ?? string.Empty;
}

/// <summary>
/// Semantic design tokens exposed as <c>--kern-*</c> CSS custom properties.
/// Defaults pass WCAG Level AA (4.5:1 text, 3:1 borders/focus) in both light and dark modes.
/// </summary>
public sealed record KernThemeTokens
{
    public KernColorValue Bg { get; init; } = KernColorValue.FromPair("#f6f8f8", "#0e1517");

    public KernColorValue Surface { get; init; } = KernColorValue.FromPair("#ffffff", "#162023");

    public KernColorValue SurfaceSubtle { get; init; } = KernColorValue.FromPair("#ecf1f1", "#1e2a2e");

    public KernColorValue Border { get; init; } = KernColorValue.FromPair("#d5dfe0", "#2d3c41");

    public KernColorValue Ink { get; init; } = KernColorValue.FromPair("#10201f", "#e9f1f2");

    public KernColorValue InkMuted { get; init; } = KernColorValue.FromPair("#4c5f61", "#9fb1b5");

    public KernColorValue Accent { get; init; } = KernColorValue.FromPair("#0b6072", "#6fc9dc");

    public KernColorValue OnAccent { get; init; } = KernColorValue.FromPair("#ffffff", "#06191e");

    public KernColorValue Danger { get; init; } = KernColorValue.FromPair("#b3202c", "#ff9490");

    public KernColorValue DangerSurface { get; init; } = KernColorValue.FromPair("#fdeeee", "#3a171a");

    public KernColorValue OnDanger { get; init; } = KernColorValue.FromPair("#ffffff", "#2b0a0c");

    public KernColorValue Success { get; init; } = KernColorValue.FromPair("#1c6b3a", "#7fd49b");

    public KernColorValue SuccessSurface { get; init; } = KernColorValue.FromPair("#e8f5ec", "#12301e");

    public KernColorValue Warning { get; init; } = KernColorValue.FromPair("#7a4a00", "#f0c36a");

    public KernColorValue WarningSurface { get; init; } = KernColorValue.FromPair("#fdf3dc", "#35280d");

    public KernColorValue? FieldBorder { get; init; }

    public KernColorValue? AccentSurface { get; init; }

    public string Radius { get; init; } = "0.625rem";

    public string FontSans { get; init; } = "system-ui, -apple-system, \"Segoe UI\", Roboto, sans-serif";

    public string FontMono { get; init; } = "ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace";

    public string ColorScheme { get; init; } = "light dark";

    public static KernThemeTokens Default { get; } = new();

    public void Validate()
    {
        _ = KernBrandCssValidator.ValidateRadius(Radius, nameof(Radius));
        _ = KernBrandCssValidator.ValidateFontStack(FontSans, nameof(FontSans));
        _ = KernBrandCssValidator.ValidateFontStack(FontMono, nameof(FontMono));
        _ = KernBrandCssValidator.ValidateColorScheme(ColorScheme, nameof(ColorScheme));
    }
}

/// <summary>
/// Application branding metadata and semantic theme tokens shared across every Kern surface.
/// </summary>
public sealed record KernBrand
{
    public string Name { get; init; } = "Kern";

    public string? Logo { get; init; }

    public string? LogoDark { get; init; }

    public string? Favicon { get; init; }

    public string? AppleTouchIcon { get; init; }

    public KernThemeTokens Tokens { get; init; } = KernThemeTokens.Default;

    public bool EnableKolam { get; init; } = true;

    public static KernBrand Default { get; } = new();

    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Tokens);
        Tokens.Validate();
        _ = KernBrandCssValidator.ValidateOptionalAssetPath(Logo, nameof(Logo));
        _ = KernBrandCssValidator.ValidateOptionalAssetPath(LogoDark, nameof(LogoDark));
        _ = KernBrandCssValidator.ValidateOptionalAssetPath(Favicon, nameof(Favicon));
        _ = KernBrandCssValidator.ValidateOptionalAssetPath(AppleTouchIcon, nameof(AppleTouchIcon));
    }
}
