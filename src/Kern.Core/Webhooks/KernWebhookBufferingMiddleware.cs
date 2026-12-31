using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Core.Webhooks;

/// <summary>
/// Enables bounded request buffering on endpoints marked with <see cref="KernWebhookMetadata"/>
/// before Minimal API model binding consumes the body stream.
/// </summary>
public sealed class KernWebhookBufferingMiddleware
{
    private const int _bufferThresholdBytes = 65_536;
    private readonly RequestDelegate _next;

    public KernWebhookBufferingMiddleware(RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(next);
        _next = next;
    }

    public async Task InvokeAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        Endpoint? endpoint = httpContext.GetEndpoint();
        KernWebhookMetadata? metadata = endpoint?.Metadata.GetMetadata<KernWebhookMetadata>();
        if (metadata is null)
        {
            await _next(httpContext);
            return;
        }

        KernWebhookOptions? options = httpContext.RequestServices.GetService<KernWebhookOptions>();
        WebhookVerificationScheme? scheme = options?.GetScheme(metadata.SchemeName);
        if (scheme is null)
        {
            await _next(httpContext);
            return;
        }

        if (httpContext.Request.ContentLength is long contentLength && contentLength > scheme.MaxRequestBodyBytes)
        {
            KernWebhookSignatureEndpointFilter.RecordMetric(metadata.SchemeName, "payload_too_large");
            await KernWebhookSignatureEndpointFilter.CreateProblem(
                StatusCodes.Status413PayloadTooLarge,
                "Webhook Payload Too Large",
                $"Request body exceeds the maximum webhook payload limit of {scheme.MaxRequestBodyBytes} bytes.",
                "webhook_payload_too_large",
                httpContext.Request.Path).ExecuteAsync(httpContext);
            return;
        }

        if (!httpContext.Request.Body.CanSeek)
        {
            httpContext.Request.EnableBuffering(_bufferThresholdBytes, scheme.MaxRequestBodyBytes);
        }

        await _next(httpContext);
    }
}
