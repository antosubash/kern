using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Kern.Inertia;

internal sealed class InertiaResult(string component, InertiaProps props) : IResult
{
    private const string _embeddedTemplateResourceName = "Kern.Inertia.Templates.app.html";
    internal const string LivePropKey = "_kernLive";

    private static readonly Lazy<string> _embeddedTemplate = new(LoadEmbeddedTemplate);
    private static readonly JsonSerializerOptions _pageJsonOptions = CreatePageJsonOptions();

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        KernInertiaState state = KernInertiaState.TryGet(httpContext)
            ?? throw new InvalidOperationException(
                "Inertia middleware has not been configured. Call app.UseKernInertia() before mapping Inertia routes.");

        CancellationToken cancellationToken = httpContext.RequestAborted;
        TimeProvider timeProvider = httpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;

        InertiaResolvedProps resolved = await InertiaPropResolver.ResolveAsync(
            httpContext,
            component,
            state.Shared,
            props,
            state.ValidationErrors,
            timeProvider,
            cancellationToken);

        if (resolved.LiveChannels.Count > 0)
        {
            resolved.Props[LivePropKey] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["hubUrl"] = state.Options.RealtimeHubPath,
                ["channels"] = resolved.LiveChannels,
            };
        }

        string url = $"{httpContext.Request.PathBase}{httpContext.Request.Path}{httpContext.Request.QueryString}";
        Dictionary<string, object?> payload = BuildPagePayload(component, resolved, url, state);
        string pageJson = JsonSerializer.Serialize(payload, _pageJsonOptions);

        AppendVaryInertia(httpContext.Response.Headers);

        bool isInertiaRequest = string.Equals(
            httpContext.Request.Headers[InertiaHeaderNames.Inertia].FirstOrDefault(),
            "true",
            StringComparison.OrdinalIgnoreCase);

        if (isInertiaRequest)
        {
            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = "application/json; charset=utf-8";
            httpContext.Response.Headers[InertiaHeaderNames.Inertia] = "true";
            await httpContext.Response.WriteAsync(pageJson, cancellationToken);
            return;
        }

        string template = await LoadRootTemplateAsync(httpContext, state.Options, cancellationToken);
        string headTags = ResolveHeadTags(httpContext, state);
        string encodedTitle = HtmlEncoder.Default.Encode(state.Options.DefaultTitle);
        string encodedRootId = HtmlEncoder.Default.Encode(state.Options.RootId);
        string encodedPageJson = HtmlEncoder.Default.Encode(pageJson);
        string body = $"<div id=\"{encodedRootId}\" data-page=\"{encodedPageJson}\"></div>";

        string html = template
            .Replace("{{title}}", encodedTitle, StringComparison.Ordinal)
            .Replace("{{head}}", headTags, StringComparison.Ordinal)
            .Replace("{{body}}", body, StringComparison.Ordinal);

        httpContext.Response.StatusCode = StatusCodes.Status200OK;
        httpContext.Response.ContentType = "text/html; charset=utf-8";
        await httpContext.Response.WriteAsync(html, cancellationToken);
    }

    private static Dictionary<string, object?> BuildPagePayload(
        string component,
        InertiaResolvedProps resolved,
        string url,
        KernInertiaState state)
    {
        Dictionary<string, object?> payload = new(StringComparer.Ordinal)
        {
            ["component"] = component,
            ["props"] = resolved.Props,
            ["url"] = url,
            ["version"] = state.Version,
        };

        if (state.EncryptHistory)
        {
            payload["encryptHistory"] = true;
        }

        if (state.ClearHistory)
        {
            payload["clearHistory"] = true;
        }

        if (resolved.DeferredProps.Count > 0)
        {
            payload["deferredProps"] = resolved.DeferredProps;
        }

        if (resolved.MergeProps.Count > 0)
        {
            payload["mergeProps"] = resolved.MergeProps;
        }

        if (resolved.PrependProps.Count > 0)
        {
            payload["prependProps"] = resolved.PrependProps;
        }

        if (resolved.DeepMergeProps.Count > 0)
        {
            payload["deepMergeProps"] = resolved.DeepMergeProps;
        }

        if (resolved.MatchPropsOn.Count > 0)
        {
            payload["matchPropsOn"] = resolved.MatchPropsOn;
        }

        if (resolved.OnceProps.Count > 0)
        {
            payload["onceProps"] = resolved.OnceProps;
        }

        return payload;
    }

    private static string ResolveHeadTags(HttpContext httpContext, KernInertiaState state)
    {
        if (state.Options.HeadTags is not null)
        {
            return state.Options.HeadTags(httpContext);
        }

        return state.Options.UseVite
            ? state.Vite.RenderTagsWithNonce(Kern.Core.Security.KernCspNonce.Get(httpContext))
            : string.Empty;
    }

    private static async Task<string> LoadRootTemplateAsync(
        HttpContext httpContext,
        KernInertiaOptions options,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(options.RootTemplate))
        {
            return options.RootTemplate;
        }

        string rootView = options.RootView;
        ArgumentException.ThrowIfNullOrWhiteSpace(rootView);
        if (rootView.Contains("..", StringComparison.Ordinal) ||
            rootView.Contains('/', StringComparison.Ordinal) ||
            rootView.Contains('\\', StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Inertia RootView '{rootView}' must be a simple view name without path separators.");
        }

        IHostEnvironment? environment = httpContext.RequestServices.GetService<IHostEnvironment>();
        if (environment is not null)
        {
            string diskPath = Path.Combine(environment.ContentRootPath, "Resources", "views", $"{rootView}.html");
            if (File.Exists(diskPath))
            {
                return await File.ReadAllTextAsync(diskPath, cancellationToken);
            }
        }

        return _embeddedTemplate.Value;
    }

    private static void AppendVaryInertia(IHeaderDictionary headers)
    {
        foreach (string existing in headers.GetCommaSeparatedValues(InertiaHeaderNames.Vary))
        {
            if (string.Equals(existing, InertiaHeaderNames.Inertia, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        headers.AppendCommaSeparatedValues(InertiaHeaderNames.Vary, InertiaHeaderNames.Inertia);
    }

    private static string LoadEmbeddedTemplate()
    {
        using Stream stream = typeof(InertiaResult).Assembly.GetManifestResourceStream(_embeddedTemplateResourceName)
            ?? throw new InvalidOperationException(
                $"Embedded Inertia root template '{_embeddedTemplateResourceName}' was not found.");

        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    }

    private static JsonSerializerOptions CreatePageJsonOptions()
    {
        JsonSerializerOptions options = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DictionaryKeyPolicy = null,
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
