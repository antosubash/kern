using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Kern.Core.Idempotency;

/// <summary>
/// Enables bounded request buffering and performs early key/size validation on endpoints marked
/// with <see cref="KernIdempotencyMetadata"/> before Minimal API model binding consumes the body stream.
/// </summary>
public sealed class KernIdempotencyBufferingMiddleware
{
    private const int _bufferThresholdBytes = 65_536;
    private readonly RequestDelegate _next;

    public KernIdempotencyBufferingMiddleware(RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(next);
        _next = next;
    }

    public async Task InvokeAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        Endpoint? endpoint = httpContext.GetEndpoint();
        if (endpoint?.Metadata.GetMetadata<KernIdempotencyMetadata>() is null ||
            !KernIdempotencyValidation.IsUnsafeMethod(httpContext.Request.Method))
        {
            await _next(httpContext);
            return;
        }

        KernIdempotencyOptions options = httpContext.RequestServices.GetService<KernIdempotencyOptions>()
            ?? new KernIdempotencyOptions();

        if (!httpContext.Request.Headers.TryGetValue(options.HeaderName, out StringValues headerValues) ||
            headerValues.Count == 0)
        {
            await _next(httpContext);
            return;
        }

        IIdempotencyStore? store = httpContext.RequestServices.GetService<IIdempotencyStore>();
        string driverName = store?.DriverName ?? "unregistered";

        if (headerValues.Count > 1)
        {
            KernIdempotencyEndpointFilter.RecordMetric("invalid_key", driverName);
            await KernIdempotencyEndpointFilter.CreateProblem(
                StatusCodes.Status400BadRequest,
                "Invalid Idempotency-Key",
                $"Multiple '{options.HeaderName}' header values are not allowed.",
                "idempotency_key_invalid",
                retryable: false,
                httpContext.Request.Path).ExecuteAsync(httpContext);
            return;
        }

        string rawKey = headerValues[0] ?? string.Empty;
        if (!KernIdempotencyValidation.TryValidateKey(rawKey, options.MaxKeyLength, out string? keyError))
        {
            KernIdempotencyEndpointFilter.RecordMetric("invalid_key", driverName);
            await KernIdempotencyEndpointFilter.CreateProblem(
                StatusCodes.Status400BadRequest,
                "Invalid Idempotency-Key",
                keyError!,
                "idempotency_key_invalid",
                retryable: false,
                httpContext.Request.Path).ExecuteAsync(httpContext);
            return;
        }

        if (httpContext.Request.ContentLength is long contentLength && contentLength > options.MaxRequestBodyBytes)
        {
            KernIdempotencyEndpointFilter.RecordMetric("request_too_large", driverName);
            await KernIdempotencyEndpointFilter.CreateProblem(
                StatusCodes.Status413PayloadTooLarge,
                "Request Body Too Large",
                $"Request body exceeds the maximum idempotency hashing limit of {options.MaxRequestBodyBytes} bytes.",
                "idempotency_request_too_large",
                retryable: false,
                httpContext.Request.Path).ExecuteAsync(httpContext);
            return;
        }

        if (!httpContext.Request.Body.CanSeek)
        {
            httpContext.Request.EnableBuffering(_bufferThresholdBytes, options.MaxRequestBodyBytes);
        }

        await _next(httpContext);
    }
}
