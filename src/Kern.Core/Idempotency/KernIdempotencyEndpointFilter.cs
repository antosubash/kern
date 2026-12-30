using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using Kern.Core.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Kern.Core.Idempotency;

/// <summary>
/// Minimal API endpoint filter enforcing HTTP <c>Idempotency-Key</c> validation, atomic claim
/// coordination, conflict/mismatch detection, bounded response capture, and safe replay (Rule 14).
/// </summary>
public sealed partial class KernIdempotencyEndpointFilter : IEndpointFilter
{
    private const int _hashBufferSize = 16_384;
    private static readonly TimeSpan _cleanupTimeout = TimeSpan.FromSeconds(5);

    private readonly bool? _requiredOverride;

    public KernIdempotencyEndpointFilter(bool? required = null)
    {
        _requiredOverride = required;
    }

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        HttpContext httpContext = context.HttpContext;
        if (!KernIdempotencyValidation.IsUnsafeMethod(httpContext.Request.Method))
        {
            return await next(context);
        }

        IIdempotencyStore? store = httpContext.RequestServices.GetService<IIdempotencyStore>();
        if (store is null)
        {
            throw new InvalidOperationException(
                "Endpoint requires idempotency, but no IIdempotencyStore is registered. Register KernIdempotencyPackage or IIdempotencyStore in DI.");
        }

        KernIdempotencyOptions options = httpContext.RequestServices.GetService<KernIdempotencyOptions>()
            ?? new KernIdempotencyOptions();
        ILogger<KernIdempotencyEndpointFilter>? logger =
            httpContext.RequestServices.GetService<ILogger<KernIdempotencyEndpointFilter>>();

        bool required = _requiredOverride ?? options.RequiredByDefault;

        if (!httpContext.Request.Headers.TryGetValue(options.HeaderName, out StringValues headerValues) ||
            headerValues.Count == 0)
        {
            if (required)
            {
                RecordMetric("missing_key", store.DriverName);
                return CreateProblem(
                    StatusCodes.Status400BadRequest,
                    "Missing Idempotency-Key",
                    $"The '{options.HeaderName}' header is required for this endpoint.",
                    "idempotency_key_missing",
                    retryable: false,
                    httpContext.Request.Path);
            }

            return await next(context);
        }

        if (headerValues.Count > 1)
        {
            RecordMetric("invalid_key", store.DriverName);
            return CreateProblem(
                StatusCodes.Status400BadRequest,
                "Invalid Idempotency-Key",
                $"Multiple '{options.HeaderName}' header values are not allowed.",
                "idempotency_key_invalid",
                retryable: false,
                httpContext.Request.Path);
        }

        string rawKey = headerValues[0] ?? string.Empty;
        if (!KernIdempotencyValidation.TryValidateKey(rawKey, options.MaxKeyLength, out string? keyError))
        {
            RecordMetric("invalid_key", store.DriverName);
            return CreateProblem(
                StatusCodes.Status400BadRequest,
                "Invalid Idempotency-Key",
                keyError!,
                "idempotency_key_invalid",
                retryable: false,
                httpContext.Request.Path);
        }

        string keyHash = KernIdempotencyValidation.ComputeTelemetryHash(rawKey);
        using Activity? activity = KernDiagnostics.IdempotencySource.StartActivity("kern.idempotency.handle");
        activity?.SetTag("kern.idempotency.driver", store.DriverName);
        activity?.SetTag("kern.idempotency.key_hash", keyHash);

        CancellationToken ct = httpContext.RequestAborted;
        (bool ok, byte[]? bodyHash) = await TryComputeBodyHashAsync(httpContext.Request, options.MaxRequestBodyBytes, ct);
        if (!ok)
        {
            activity?.SetTag("kern.idempotency.outcome", "request_too_large");
            RecordMetric("request_too_large", store.DriverName);
            return CreateProblem(
                StatusCodes.Status413PayloadTooLarge,
                "Request Body Too Large",
                $"Request body exceeds the maximum idempotency hashing limit of {options.MaxRequestBodyBytes} bytes.",
                "idempotency_request_too_large",
                retryable: false,
                httpContext.Request.Path);
        }

        string method = httpContext.Request.Method;
        string path = httpContext.Request.Path.Value ?? "/";
        string partitionKey = KernIdempotencyValidation.ResolvePartitionKey(httpContext, options.PartitionKeyResolver);
        string scopeHash = KernIdempotencyValidation.ComputeScopeHash(rawKey, partitionKey, method, path);
        string requestHash = KernIdempotencyValidation.ComputeRequestHash(
            method,
            path,
            httpContext.Request.QueryString.Value,
            httpContext.Request.ContentType,
            bodyHash);

        await store.EnsureSchemaAsync(ct);

        Guid ownerToken = Guid.NewGuid();
        IdempotencyClaimResult claim = await store.TryClaimAsync(
            scopeHash,
            requestHash,
            ownerToken,
            options.InFlightTimeout,
            ct);

        switch (claim.State)
        {
            case IdempotencyClaimState.InProgress:
                activity?.SetTag("kern.idempotency.outcome", "conflict");
                RecordMetric("conflict", store.DriverName);
                return CreateProblem(
                    StatusCodes.Status409Conflict,
                    "Idempotent Request In Progress",
                    "A request with this Idempotency-Key is currently being processed. Retry shortly.",
                    "idempotency_in_progress",
                    retryable: true,
                    httpContext.Request.Path);

            case IdempotencyClaimState.HashMismatch:
                activity?.SetTag("kern.idempotency.outcome", "mismatch");
                RecordMetric("mismatch", store.DriverName);
                return CreateProblem(
                    StatusCodes.Status422UnprocessableEntity,
                    "Idempotency-Key Payload Mismatch",
                    "The supplied Idempotency-Key was already used with a different request payload.",
                    "idempotency_key_reused",
                    retryable: false,
                    httpContext.Request.Path);

            case IdempotencyClaimState.Completed:
                activity?.SetTag("kern.idempotency.outcome", "replayed");
                RecordMetric("replayed", store.DriverName);
                return new IdempotencyReplayResult(claim.Response!, options.ReplayedHeaderName);

            case IdempotencyClaimState.Claimed:
                return await ExecuteAndCaptureAsync(
                    context,
                    next,
                    store,
                    options,
                    logger,
                    activity,
                    scopeHash,
                    requestHash,
                    keyHash,
                    ownerToken);

            default:
                throw new InvalidOperationException($"Unsupported idempotency claim state: {claim.State}.");
        }
    }

    private static async ValueTask<object?> ExecuteAndCaptureAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next,
        IIdempotencyStore store,
        KernIdempotencyOptions options,
        ILogger<KernIdempotencyEndpointFilter>? logger,
        Activity? activity,
        string scopeHash,
        string requestHash,
        string keyHash,
        Guid ownerToken)
    {
        HttpContext httpContext = context.HttpContext;
        Stream originalBody = httpContext.Response.Body;
        using TeeCaptureStream captureStream = new(originalBody, options.MaxResponseBytes);
        httpContext.Response.Body = captureStream;

        bool completed = false;
        try
        {
            object? result = await next(context);
            await ExecuteResultAsync(result, httpContext);
            await captureStream.FlushAsync(httpContext.RequestAborted);

            int statusCode = httpContext.Response.StatusCode;
            if (captureStream.Overflowed)
            {
                activity?.SetTag("kern.idempotency.outcome", "bypass_oversized");
                RecordMetric("bypass_oversized", store.DriverName);
                await SafeReleaseAsync(store, scopeHash, ownerToken, keyHash, logger);
                return Results.Empty;
            }

            if (!KernIdempotencyValidation.ShouldCacheStatusCode(statusCode))
            {
                activity?.SetTag("kern.idempotency.outcome", "released");
                RecordMetric("released", store.DriverName);
                await SafeReleaseAsync(store, scopeHash, ownerToken, keyHash, logger);
                return Results.Empty;
            }

            Dictionary<string, string[]> safeHeaders = KernIdempotencyValidation.FilterSafeResponseHeaders(
                httpContext.Response.Headers,
                options.AllowedResponseHeaders);

            IdempotencyRecord record = new(
                statusCode,
                httpContext.Response.ContentType,
                safeHeaders,
                captureStream.GetCapturedBytes());

            using CancellationTokenSource cleanupCts = new(_cleanupTimeout);
            bool stored = await store.CompleteAsync(
                scopeHash,
                ownerToken,
                requestHash,
                record,
                options.Ttl,
                cleanupCts.Token);

            if (!stored && logger is not null)
            {
                LogLostClaim(logger, keyHash, store.DriverName);
            }

            completed = true;
            activity?.SetTag("kern.idempotency.outcome", "completed");
            RecordMetric("completed", store.DriverName);
            return Results.Empty;
        }
        catch
        {
            if (!completed)
            {
                activity?.SetTag("kern.idempotency.outcome", "released");
                RecordMetric("released", store.DriverName);
                await SafeReleaseAsync(store, scopeHash, ownerToken, keyHash, logger);
            }

            throw;
        }
        finally
        {
            httpContext.Response.Body = originalBody;
        }
    }

    private static async Task ExecuteResultAsync(object? result, HttpContext httpContext)
    {
        switch (result)
        {
            case null:
                return;
            case IResult httpResult:
                await httpResult.ExecuteAsync(httpContext);
                return;
            case string text:
                if (string.IsNullOrEmpty(httpContext.Response.ContentType))
                {
                    httpContext.Response.ContentType = "text/plain; charset=utf-8";
                }

                await httpContext.Response.WriteAsync(text, httpContext.RequestAborted);
                return;
            default:
                await Results.Json(result, statusCode: httpContext.Response.StatusCode).ExecuteAsync(httpContext);
                return;
        }
    }

    private static async Task<(bool Ok, byte[]? Hash)> TryComputeBodyHashAsync(
        HttpRequest request,
        long maxBodyBytes,
        CancellationToken cancellationToken)
    {
        if (request.ContentLength is long contentLength)
        {
            if (contentLength > maxBodyBytes)
            {
                return (false, null);
            }

            if (contentLength == 0)
            {
                return (true, SHA256.HashData([]));
            }
        }

        if (!request.Body.CanSeek)
        {
            request.EnableBuffering();
        }

        long initialPosition = request.Body.Position;
        if (request.Body.CanSeek)
        {
            request.Body.Position = 0;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(_hashBufferSize);
        try
        {
            using IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long totalRead = 0;

            while (true)
            {
                int read = await request.Body.ReadAsync(buffer.AsMemory(0, _hashBufferSize), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                if (totalRead > maxBodyBytes)
                {
                    return (false, null);
                }

                hasher.AppendData(buffer, 0, read);
            }

            return (true, hasher.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (request.Body.CanSeek)
            {
                request.Body.Position = initialPosition;
            }
        }
    }

    private static async Task SafeReleaseAsync(
        IIdempotencyStore store,
        string scopeHash,
        Guid ownerToken,
        string keyHash,
        ILogger<KernIdempotencyEndpointFilter>? logger)
    {
        try
        {
            using CancellationTokenSource cleanupCts = new(_cleanupTimeout);
            _ = await store.ReleaseAsync(scopeHash, ownerToken, cleanupCts.Token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (logger is not null)
            {
                LogReleaseFailure(logger, keyHash, store.DriverName, ex.GetType().Name);
            }
        }
    }

    internal static Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult CreateProblem(
        int statusCode,
        string title,
        string detail,
        string code,
        bool retryable,
        PathString instance) =>
        TypedResults.Problem(
            detail: detail,
            instance: instance.HasValue ? instance.Value : null,
            statusCode: statusCode,
            title: title,
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = code,
                ["retryable"] = retryable,
            });

    internal static void RecordMetric(string outcome, string driver)
    {
        TagList tags = new()
        {
            { "kern.idempotency.outcome", outcome },
            { "kern.idempotency.driver", driver },
        };
        KernDiagnostics.IdempotencyRequests.Add(1, tags);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Idempotency claim for key hash {KeyHash} on driver {Driver} was lost before completion.")]
    private static partial void LogLostClaim(ILogger logger, string keyHash, string driver);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Failed to release idempotency claim for key hash {KeyHash} on driver {Driver} ({ExceptionType}).")]
    private static partial void LogReleaseFailure(ILogger logger, string keyHash, string driver, string exceptionType);

    private sealed class IdempotencyReplayResult(IdempotencyRecord record, string replayedHeaderName) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            HttpResponse response = httpContext.Response;
            response.StatusCode = record.StatusCode;

            foreach (KeyValuePair<string, string[]> header in record.Headers)
            {
                if (KernIdempotencyValidation.IsForbiddenResponseHeader(header.Key))
                {
                    continue;
                }

                response.Headers[header.Key] = new StringValues(header.Value);
            }

            if (!string.IsNullOrEmpty(record.ContentType))
            {
                response.ContentType = record.ContentType;
            }

            response.Headers[replayedHeaderName] = "true";

            bool canHaveBody = record.StatusCode != StatusCodes.Status204NoContent &&
                record.StatusCode != StatusCodes.Status304NotModified;

            if (canHaveBody)
            {
                response.ContentLength = record.Body.Length;
                if (record.Body.Length > 0)
                {
                    await response.Body.WriteAsync(record.Body, httpContext.RequestAborted);
                }
            }
        }
    }
}
