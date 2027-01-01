using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace Kern.Core.UI;

/// <summary>
/// Pre-rendered, content-hashed <c>/_kern/theme.css</c> stylesheet emitting <c>--kern-*</c>
/// CSS custom properties using CSS <c>light-dark()</c> and <c>color-mix()</c>.
/// </summary>
public sealed class KernThemeStylesheet
{
    public const string AssetPath = "/_kern/theme.css";

    private const string _calculatedFieldBorder = "color-mix(in oklab, var(--kern-ink-muted) 72%, var(--kern-surface))";
    private const string _calculatedAccentSurface = "color-mix(in oklab, var(--kern-accent) 11%, var(--kern-surface))";
    private const string _calculatedAccentHover = "color-mix(in oklab, var(--kern-accent) 88%, var(--kern-ink))";
    private const string _calculatedAccentDeep =
        "light-dark(oklch(from var(--kern-accent) 0.35 min(c, 0.16) h / 1), oklch(from var(--kern-accent) 0.28 calc(min(c, 0.16) * 0.5) h / 1))";

    private KernThemeStylesheet(byte[] body, string digest, string path)
    {
        Body = body;
        Digest = digest;
        Path = path;
        Href = $"{path}?v={digest}";
    }

    public ReadOnlyMemory<byte> Body { get; }

    public string Digest { get; }

    public string Path { get; }

    public string Href { get; }

    public static KernThemeStylesheet FromTokens(
        KernThemeTokens tokens,
        string path = AssetPath,
        string? kolamHref = null)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        tokens.Validate();

        byte[] body = RenderCss(tokens, kolamHref);
        string digest = Convert.ToHexStringLower(SHA256.HashData(body))[..12];
        return new KernThemeStylesheet(body, digest, path);
    }

    public static byte[] RenderCss(KernThemeTokens tokens, string? kolamHref = null)
    {
        ArgumentNullException.ThrowIfNull(tokens);

        StringBuilder sb = new(1536);
        sb.AppendLine(":root {");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-color-scheme: {tokens.ColorScheme};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  color-scheme: {tokens.ColorScheme};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-bg: {tokens.Bg.ToCss()};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-surface: {tokens.Surface.ToCss()};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-surface-subtle: {tokens.SurfaceSubtle.ToCss()};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-border: {tokens.Border.ToCss()};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-ink: {tokens.Ink.ToCss()};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-ink-muted: {tokens.InkMuted.ToCss()};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-accent: {tokens.Accent.ToCss()};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-on-accent: {tokens.OnAccent.ToCss()};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-danger: {tokens.Danger.ToCss()};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-danger-surface: {tokens.DangerSurface.ToCss()};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-on-danger: {tokens.OnDanger.ToCss()};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-success: {tokens.Success.ToCss()};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-success-surface: {tokens.SuccessSurface.ToCss()};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-warning: {tokens.Warning.ToCss()};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-warning-surface: {tokens.WarningSurface.ToCss()};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-field-border: {tokens.FieldBorder?.ToCss() ?? _calculatedFieldBorder};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-accent-surface: {tokens.AccentSurface?.ToCss() ?? _calculatedAccentSurface};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-accent-hover: {_calculatedAccentHover};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-accent-deep: {_calculatedAccentDeep};");
        sb.AppendLine("  --kern-on-accent-deep: #ffffff;");
        sb.AppendLine("  --kern-focus: var(--kern-accent);");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-radius: {tokens.Radius};");
        sb.AppendLine("  --kern-radius-sm: calc(var(--kern-radius) * 0.75);");
        sb.AppendLine("  --kern-radius-lg: calc(var(--kern-radius) * 1.5);");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-font-sans: {tokens.FontSans};");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-font-mono: {tokens.FontMono};");

        if (!string.IsNullOrWhiteSpace(kolamHref))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  --kern-kolam: url(\"{kolamHref}\");");
        }

        sb.AppendLine("  --kern-text: var(--kern-ink);");
        sb.AppendLine("  --kern-text-muted: var(--kern-ink-muted);");
        sb.AppendLine("  --kern-accent-contrast: var(--kern-on-accent);");
        sb.AppendLine("  --kern-success-bg: var(--kern-success-surface);");
        sb.AppendLine("  --kern-success-text: var(--kern-success);");
        sb.AppendLine("  --kern-warning-bg: var(--kern-warning-surface);");
        sb.AppendLine("  --kern-warning-text: var(--kern-warning);");
        sb.AppendLine("  --kern-danger-bg: var(--kern-danger-surface);");
        sb.AppendLine("  --kern-danger-text: var(--kern-danger);");
        sb.AppendLine("  --kern-info-bg: var(--kern-accent-surface);");
        sb.AppendLine("  --kern-info-text: var(--kern-accent);");
        sb.AppendLine("}");
        sb.AppendLine(":root[data-theme=\"light\"] { --kern-color-scheme: light; color-scheme: light; }");
        sb.AppendLine(":root[data-theme=\"dark\"] { --kern-color-scheme: dark; color-scheme: dark; }");

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    public static IResult CreateHashedResult(ReadOnlyMemory<byte> body, string contentType, bool isCurrent) =>
        new HashedAssetResult(body, contentType, isCurrent);

    private sealed class HashedAssetResult(ReadOnlyMemory<byte> body, string contentType, bool isCurrent) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = contentType;
            httpContext.Response.Headers.CacheControl = isCurrent
                ? "public, max-age=31536000, immutable"
                : "no-cache";
            httpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
            await httpContext.Response.Body.WriteAsync(body, httpContext.RequestAborted);
        }
    }
}
