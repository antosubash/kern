using System.Net;
using System.Text;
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
/// Single-pass HTML-to-plain-text converter that derives a readable plain-text fallback
/// from rendered Razor HTML without regex backtracking or intermediate string splits.
/// </summary>
public static class HtmlToPlainTextConverter
{
    public static string Convert(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        ReadOnlySpan<char> span = html.AsSpan();
        StringBuilder output = new(Math.Min(html.Length, 4096));

        bool pendingSpace = false;
        int consecutiveNewlines = 0;
        int i = 0;

        while (i < span.Length)
        {
            if (span[i] == '<')
            {
                if (TrySkipComment(span, ref i))
                {
                    continue;
                }

                int tagStart = i + 1;
                int tagEnd = FindTagEnd(span, tagStart);
                if (tagEnd < 0)
                {
                    break;
                }

                ReadOnlySpan<char> tagContent = span[tagStart..tagEnd];
                ReadOnlySpan<char> tagName = ExtractTagName(tagContent, out bool isClosing);

                bool isSelfClosing = tagContent.TrimEnd().EndsWith('/');
                if (!isClosing && !isSelfClosing && (tagName.Equals("script", StringComparison.OrdinalIgnoreCase)
                    || tagName.Equals("style", StringComparison.OrdinalIgnoreCase)))
                {
                    i = SkipRawElement(span, tagEnd + 1, tagName);
                    continue;
                }

                if (IsLineBreakOrBlockTag(tagName))
                {
                    EmitNewline(output, ref pendingSpace, ref consecutiveNewlines);
                }

                i = tagEnd + 1;
                continue;
            }

            int textStart = i;
            bool hasEntity = false;
            while (i < span.Length && span[i] != '<')
            {
                if (span[i] == '&')
                {
                    hasEntity = true;
                }

                i++;
            }

            ReadOnlySpan<char> chunk = span[textStart..i];
            if (hasEntity)
            {
                string decoded = WebUtility.HtmlDecode(chunk.ToString());
                AppendNormalizedText(decoded.AsSpan(), output, ref pendingSpace, ref consecutiveNewlines);
            }
            else
            {
                AppendNormalizedText(chunk, output, ref pendingSpace, ref consecutiveNewlines);
            }
        }

        while (output.Length > 0 && (output[^1] == '\n' || output[^1] == ' '))
        {
            output.Length--;
        }

        return output.ToString();
    }

    private static bool TrySkipComment(ReadOnlySpan<char> span, ref int index)
    {
        if (index + 3 < span.Length && span.Slice(index, 4).Equals("<!--", StringComparison.Ordinal))
        {
            int end = span[(index + 4)..].IndexOf("-->", StringComparison.Ordinal);
            index = end < 0 ? span.Length : index + 4 + end + 3;
            return true;
        }

        return false;
    }

    private static int FindTagEnd(ReadOnlySpan<char> span, int start)
    {
        char quote = '\0';
        for (int i = start; i < span.Length; i++)
        {
            char ch = span[i];
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    quote = '\0';
                }
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
            }
            else if (ch == '>')
            {
                return i;
            }
        }

        return -1;
    }

    private static ReadOnlySpan<char> ExtractTagName(ReadOnlySpan<char> tagContent, out bool isClosing)
    {
        int i = 0;
        while (i < tagContent.Length && char.IsWhiteSpace(tagContent[i]))
        {
            i++;
        }

        isClosing = i < tagContent.Length && tagContent[i] == '/';
        if (isClosing)
        {
            i++;
        }

        int nameStart = i;
        while (i < tagContent.Length && !char.IsWhiteSpace(tagContent[i]) && tagContent[i] != '/')
        {
            i++;
        }

        return tagContent[nameStart..i];
    }

    private static int SkipRawElement(ReadOnlySpan<char> span, int start, ReadOnlySpan<char> tagName)
    {
        int i = start;
        while (i < span.Length)
        {
            int lt = span[i..].IndexOf('<');
            if (lt < 0)
            {
                return span.Length;
            }

            i += lt;
            if (i + 2 + tagName.Length <= span.Length
                && span[i + 1] == '/'
                && span.Slice(i + 2, tagName.Length).Equals(tagName, StringComparison.OrdinalIgnoreCase))
            {
                int afterName = i + 2 + tagName.Length;
                if (afterName < span.Length && (span[afterName] == '>' || char.IsWhiteSpace(span[afterName])))
                {
                    int closeGt = span[afterName..].IndexOf('>');
                    return closeGt < 0 ? span.Length : afterName + closeGt + 1;
                }
            }

            i++;
        }

        return span.Length;
    }

    private static bool IsLineBreakOrBlockTag(ReadOnlySpan<char> tagName)
    {
        if (tagName.Length == 0)
        {
            return false;
        }

        return tagName.Equals("br", StringComparison.OrdinalIgnoreCase)
            || tagName.Equals("p", StringComparison.OrdinalIgnoreCase)
            || tagName.Equals("div", StringComparison.OrdinalIgnoreCase)
            || tagName.Equals("tr", StringComparison.OrdinalIgnoreCase)
            || tagName.Equals("li", StringComparison.OrdinalIgnoreCase)
            || tagName.Equals("blockquote", StringComparison.OrdinalIgnoreCase)
            || tagName.Equals("hr", StringComparison.OrdinalIgnoreCase)
            || (tagName.Length == 2
                && (tagName[0] == 'h' || tagName[0] == 'H')
                && tagName[1] is >= '1' and <= '6');
    }

    private static void EmitNewline(StringBuilder output, ref bool pendingSpace, ref int consecutiveNewlines)
    {
        pendingSpace = false;
        if (output.Length == 0 || consecutiveNewlines >= 2)
        {
            return;
        }

        output.Append('\n');
        consecutiveNewlines++;
    }

    private static void AppendNormalizedText(
        ReadOnlySpan<char> text,
        StringBuilder output,
        ref bool pendingSpace,
        ref int consecutiveNewlines)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch is '\r' or '\n')
            {
                if (output.Length > 0 && consecutiveNewlines == 0)
                {
                    pendingSpace = true;
                }
            }
            else if (ch is ' ' or '\t')
            {
                if (output.Length > 0 && consecutiveNewlines == 0)
                {
                    pendingSpace = true;
                }
            }
            else
            {
                if (pendingSpace)
                {
                    output.Append(' ');
                    pendingSpace = false;
                }

                output.Append(ch);
                consecutiveNewlines = 0;
            }
        }
    }
}
