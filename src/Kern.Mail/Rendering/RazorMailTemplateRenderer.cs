using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kern.Mail.Rendering;

/// <summary>
/// Renders Razor/Blazor SSR components into HTML email bodies using ASP.NET Core's built-in <see cref="HtmlRenderer"/>.
/// </summary>
public interface IKernMailTemplateRenderer
{
    Task<string> RenderAsync<TComponent>(
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
        where TComponent : IComponent;
}

public sealed class RazorMailTemplateRenderer : IKernMailTemplateRenderer
{
    private readonly IServiceScopeFactory _scopeFactory;

    public RazorMailTemplateRenderer(IServiceScopeFactory scopeFactory)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        _scopeFactory = scopeFactory;
    }

    public async Task<string> RenderAsync<TComponent>(
        IReadOnlyDictionary<string, object?>? parameters = null,
        CancellationToken cancellationToken = default)
        where TComponent : IComponent
    {
        cancellationToken.ThrowIfCancellationRequested();

        await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
        ILoggerFactory loggerFactory = scope.ServiceProvider.GetRequiredService<ILoggerFactory>();
        await using HtmlRenderer htmlRenderer = new(scope.ServiceProvider, loggerFactory);

        ParameterView parameterView = parameters is { Count: > 0 }
            ? ParameterView.FromDictionary(new Dictionary<string, object?>(parameters))
            : ParameterView.Empty;

        string html = await htmlRenderer.Dispatcher.InvokeAsync(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var output = await htmlRenderer.RenderComponentAsync<TComponent>(parameterView);
            return output.ToHtmlString();
        });

        return html;
    }
}

/// <summary>
/// Derives a readable plain-text fallback body from rendered HTML when no explicit text body is supplied.
/// </summary>
public static partial class HtmlToPlainTextConverter
{
    [GeneratedRegex(@"<(script|style)\b[^>]*>.*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex ScriptAndStylePattern();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LineBreakPattern();

    [GeneratedRegex(@"</?(p|div|tr|li|h[1-6]|blockquote|hr)\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BlockTagPattern();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex RemainingTagsPattern();

    [GeneratedRegex(@"[ \t]+", RegexOptions.CultureInvariant)]
    private static partial Regex HorizontalWhitespacePattern();

    [GeneratedRegex(@"\n{3,}", RegexOptions.CultureInvariant)]
    private static partial Regex ExcessNewlinesPattern();

    public static string Convert(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        string text = ScriptAndStylePattern().Replace(html, string.Empty);
        text = LineBreakPattern().Replace(text, "\n");
        text = BlockTagPattern().Replace(text, "\n");
        text = RemainingTagsPattern().Replace(text, string.Empty);
        text = WebUtility.HtmlDecode(text);
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

        string[] lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            lines[i] = HorizontalWhitespacePattern().Replace(lines[i], " ").Trim();
        }

        string normalized = string.Join('\n', lines);
        normalized = ExcessNewlinesPattern().Replace(normalized, "\n\n").Trim();
        return normalized;
    }
}
