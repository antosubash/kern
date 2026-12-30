using Microsoft.AspNetCore.Http;

namespace Kern.Inertia;

public sealed class KernInertiaMiddleware
{
    private readonly RequestDelegate _next;
    private readonly KernInertiaOptions _options;
    private readonly KernVite _vite;

    public KernInertiaMiddleware(RequestDelegate next, KernInertiaOptions options, KernVite vite)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(vite);

        _next = next;
        _options = options;
        _vite = vite;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        string version = _options.Version?.Invoke(context) ?? _vite.GetManifestHash();
        KernInertiaState state = new(_options, _vite, version);

        if (context.Items.TryGetValue(KernInertiaState.ValidationErrorsItemKey, out object? existingErrors) &&
            existingErrors is Dictionary<string, object?> preExisting)
        {
            state.ValidationErrors = preExisting;
        }

        context.Items[KernInertiaState.HttpContextItemKey] = state;

        bool isInertiaRequest = string.Equals(
            context.Request.Headers[InertiaHeaderNames.Inertia].FirstOrDefault(),
            "true",
            StringComparison.OrdinalIgnoreCase);

        if (isInertiaRequest &&
            HttpMethods.IsGet(context.Request.Method) &&
            !string.IsNullOrEmpty(version))
        {
            string? clientVersion = context.Request.Headers[InertiaHeaderNames.Version].FirstOrDefault();
            if (!string.IsNullOrEmpty(clientVersion) &&
                !string.Equals(clientVersion, version, StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                context.Response.Headers[InertiaHeaderNames.Location] =
                    $"{context.Request.PathBase}{context.Request.Path}{context.Request.QueryString}";
                return;
            }
        }

        if (_options.Share is not null)
        {
            InertiaProps shared = await _options.Share(context, context.RequestAborted);
            if (shared is not null)
            {
                foreach (KeyValuePair<string, object?> entry in shared)
                {
                    state.Shared[entry.Key] = entry.Value;
                }
            }
        }

        bool rewriteRedirect = isInertiaRequest && ShouldRewriteRedirect(context.Request.Method);
        if (rewriteRedirect)
        {
            context.Response.OnStarting(static stateObj =>
            {
                HttpResponse response = (HttpResponse)stateObj;
                if (response.StatusCode == StatusCodes.Status302Found)
                {
                    response.StatusCode = StatusCodes.Status303SeeOther;
                }

                return Task.CompletedTask;
            }, context.Response);
        }

        await _next(context);

        if (rewriteRedirect &&
            !context.Response.HasStarted &&
            context.Response.StatusCode == StatusCodes.Status302Found)
        {
            context.Response.StatusCode = StatusCodes.Status303SeeOther;
        }
    }

    private static bool ShouldRewriteRedirect(string method) =>
        HttpMethods.IsPut(method) ||
        HttpMethods.IsPatch(method) ||
        HttpMethods.IsDelete(method) ||
        string.Equals(method, "QUERY", StringComparison.OrdinalIgnoreCase);
}
