using System.Buffers;
using System.Diagnostics;
using Kern.Core.Diagnostics;
using Kern.Core.Idempotency;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Kern.Core.Webhooks;

/// <summary>
/// Minimal API endpoint filter enforcing incoming webhook HMAC-SHA256 signature verification,
/// strict timestamp tolerance, bounded body reading, and replay protection via <see cref="IIdempotencyStore"/>.
/// Never logs or emits signing secrets, delivery IDs, or full payloads (Rule 14).
/// </summary>
public sealed partial class KernWebhookSignatureEndpointFilter : IEndpointFilter
{
    private const int _readChunkSize = 16_384;
    private static readonly TimeSpan _cleanupTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _replayInFlightTimeout = TimeSpan.FromMinutes(2);
    private static readonly IdempotencyRecord _emptyReplayRecord = new(
        StatusCodes.Status200OK,
        ContentType: null,
        new Dictionary<string, string[]>(StringComparer.Ordinal),
        []);

    private readonly string _schemeName;

    public KernWebhookSignatureEndpointFilter(string schemeName)
    {
        if (!WebhookValidation.IsValidSchemeName(schemeName))
        {
            throw new ArgumentException(
                $"Webhook verification scheme name '{schemeName}' is invalid.",
                nameof(schemeName));
        }

        _schemeName = schemeName;
    }

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        HttpContext httpContext = context.HttpContext;
        KernWebhookOptions options = httpContext.RequestServices.GetService<KernWebhookOptions>()
            ?? throw new InvalidOperationException(
                $"Webhook verification scheme '{_schemeName}' requires KernWebhookOptions to be registered in DI.");

        WebhookVerificationScheme scheme = options.GetScheme(_schemeName)
            ?? throw new InvalidOperationException(
                $"Webhook verification scheme '{_schemeName}' is not registered in KernWebhookOptions.");

        TimeProvider timeProvider = httpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        ILogger<KernWebhookSignatureEndpointFilter>? logger =
            httpContext.RequestServices.GetService<ILogger<KernWebhookSignatureEndpointFilter>>();

        using Activity? activity = KernDiagnostics.WebhooksSource.StartActivity("kern.webhook.verify");
        activity?.SetTag("kern.webhook.scheme", _schemeName);

        if (!TryExtractSignatureAndTimestamp(httpContext.Request, scheme, out long timestamp, out IReadOnlyList<string> signatures, out string? headerCode, out string? headerError))
        {
            return FailVerification(activity, logger, httpContext.Request.Path, headerCode!, "Invalid Webhook Signature", headerError!, StatusCodes.Status401Unauthorized);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        if (!WebhookSignature.IsTimestampWithinTolerance(timestamp, now, scheme.TimestampTolerance))
        {
            return FailVerification(
                activity,
                logger,
                httpContext.Request.Path,
                "webhook_timestamp_out_of_tolerance",
                "Webhook Timestamp Rejected",
                "Webhook timestamp is outside the allowed tolerance window.",
                StatusCodes.Status401Unauthorized);
        }

        string? deliveryId = null;
        if (!string.IsNullOrWhiteSpace(scheme.DeliveryIdHeaderName) &&
            httpContext.Request.Headers.TryGetValue(scheme.DeliveryIdHeaderName, out StringValues deliveryIdValues) &&
            deliveryIdValues.Count > 0)
        {
            if (deliveryIdValues.Count > 1)
            {
                return FailVerification(
                    activity,
                    logger,
                    httpContext.Request.Path,
                    "webhook_delivery_id_invalid",
                    "Invalid Webhook Delivery ID",
                    $"Multiple '{scheme.DeliveryIdHeaderName}' header values are not allowed.",
                    StatusCodes.Status400BadRequest);
            }

            deliveryId = deliveryIdValues[0];
            if (!WebhookValidation.TryValidateDeliveryIdHeader(deliveryId, out string? idError))
            {
                return FailVerification(
                    activity,
                    logger,
                    httpContext.Request.Path,
                    "webhook_delivery_id_invalid",
                    "Invalid Webhook Delivery ID",
                    idError!,
                    StatusCodes.Status400BadRequest);
            }
        }

        CancellationToken ct = httpContext.RequestAborted;
        (bool readOk, byte[] payloadBytes) = await TryReadBoundedBodyAsync(httpContext.Request, scheme.MaxRequestBodyBytes, ct);
        if (!readOk)
        {
            RecordMetric(_schemeName, "payload_too_large");
            activity?.SetTag("kern.webhook.outcome", "payload_too_large");
            return CreateProblem(
                StatusCodes.Status413PayloadTooLarge,
                "Webhook Payload Too Large",
                $"Request body exceeds the maximum webhook payload limit of {scheme.MaxRequestBodyBytes} bytes.",
                "webhook_payload_too_large",
                httpContext.Request.Path);
        }

        List<string> secrets = await ResolveSecretsAsync(httpContext.RequestServices, scheme, ct);
        if (secrets.Count == 0)
        {
            RecordMetric(_schemeName, "secret_missing");
            activity?.SetTag("kern.webhook.outcome", "secret_missing");
            activity?.SetStatus(ActivityStatusCode.Error);
            return CreateProblem(
                StatusCodes.Status500InternalServerError,
                "Webhook Verification Misconfigured",
                "Webhook signing secret is unavailable for this scheme.",
                "webhook_secret_unavailable",
                httpContext.Request.Path);
        }

        if (!WebhookSignature.VerifyAny(secrets, timestamp, payloadBytes, signatures, out string? matchedSignatureHex))
        {
            return FailVerification(
                activity,
                logger,
                httpContext.Request.Path,
                "webhook_signature_invalid",
                "Invalid Webhook Signature",
                "Webhook signature verification failed.",
                StatusCodes.Status401Unauthorized);
        }

        if (!scheme.ReplayProtection)
        {
            RecordMetric(_schemeName, "ok");
            activity?.SetTag("kern.webhook.outcome", "ok");
            return await next(context);
        }

        IIdempotencyStore? idempotencyStore = httpContext.RequestServices.GetService<IIdempotencyStore>();
        if (idempotencyStore is null)
        {
            throw new InvalidOperationException(
                $"Webhook scheme '{_schemeName}' enables ReplayProtection, but no IIdempotencyStore is registered. Register KernIdempotencyPackage or IIdempotencyStore in DI.");
        }

        string payloadHash = WebhookSignature.ComputePayloadHash(payloadBytes);
        string scopeHash = WebhookSignature.ComputeReplayScopeHash(_schemeName, deliveryId, matchedSignatureHex!, payloadHash);
        Guid ownerToken = Guid.NewGuid();

        await idempotencyStore.EnsureSchemaAsync(ct);
        IdempotencyClaimResult claim = await idempotencyStore.TryClaimAsync(
            scopeHash,
            payloadHash,
            ownerToken,
            _replayInFlightTimeout,
            ct);

        if (claim.State != IdempotencyClaimState.Claimed)
        {
            RecordMetric(_schemeName, "replay_rejected");
            activity?.SetTag("kern.webhook.outcome", "replay_rejected");
            if (logger is not null)
            {
                LogReplayRejected(logger, _schemeName, claim.State.ToString());
            }

            return CreateProblem(
                StatusCodes.Status409Conflict,
                "Webhook Replay Detected",
                "A webhook delivery with this identifier or signature has already been received.",
                "webhook_replay_detected",
                httpContext.Request.Path);
        }

        bool settled = false;
        try
        {
            object? result = await next(context);
            int statusCode = ResolveStatusCode(result, httpContext.Response.StatusCode);

            if (statusCode >= 500)
            {
                await SafeReleaseAsync(idempotencyStore, scopeHash, ownerToken, logger);
                settled = true;
                RecordMetric(_schemeName, "handler_error");
                activity?.SetTag("kern.webhook.outcome", "handler_error");
                return result;
            }

            using CancellationTokenSource cleanupCts = new(_cleanupTimeout);
            _ = await idempotencyStore.CompleteAsync(
                scopeHash,
                ownerToken,
                payloadHash,
                _emptyReplayRecord,
                scheme.ReplayTtl,
                cleanupCts.Token);

            settled = true;
            RecordMetric(_schemeName, "ok");
            activity?.SetTag("kern.webhook.outcome", "ok");
            return result;
        }
        catch
        {
            if (!settled)
            {
                await SafeReleaseAsync(idempotencyStore, scopeHash, ownerToken, logger);
            }

            throw;
        }
    }

    private static bool TryExtractSignatureAndTimestamp(
        HttpRequest request,
        WebhookVerificationScheme scheme,
        out long timestamp,
        out IReadOnlyList<string> signatures,
        out string? errorCode,
        out string? errorDetail)
    {
        timestamp = 0;
        signatures = [];
        errorCode = null;
        errorDetail = null;

        if (!request.Headers.TryGetValue(scheme.SignatureHeaderName, out StringValues sigValues) || sigValues.Count == 0)
        {
            errorCode = "webhook_signature_missing";
            errorDetail = $"The '{scheme.SignatureHeaderName}' header is required.";
            return false;
        }

        if (sigValues.Count > 1)
        {
            errorCode = "webhook_signature_invalid";
            errorDetail = $"Multiple '{scheme.SignatureHeaderName}' header values are not allowed.";
            return false;
        }

        if (scheme.Format == WebhookSignatureFormat.TimestampedV1)
        {
            if (!WebhookSignature.TryParseTimestampedHeader(sigValues[0], out timestamp, out signatures, out string? parseError))
            {
                errorCode = "webhook_signature_invalid";
                errorDetail = parseError;
                return false;
            }

            return true;
        }

        if (!WebhookSignature.TryParseHexSignature(sigValues[0], out string hexSig, out string? hexError))
        {
            errorCode = "webhook_signature_invalid";
            errorDetail = hexError;
            return false;
        }

        string tsHeaderName = scheme.TimestampHeaderName!;
        if (!request.Headers.TryGetValue(tsHeaderName, out StringValues tsValues) || tsValues.Count == 0)
        {
            errorCode = "webhook_timestamp_missing";
            errorDetail = $"The '{tsHeaderName}' header is required.";
            return false;
        }

        if (tsValues.Count > 1)
        {
            errorCode = "webhook_timestamp_invalid";
            errorDetail = $"Multiple '{tsHeaderName}' header values are not allowed.";
            return false;
        }

        if (!WebhookSignature.TryParseTimestampHeader(tsValues[0], out timestamp, out string? tsError))
        {
            errorCode = "webhook_timestamp_invalid";
            errorDetail = tsError;
            return false;
        }

        signatures = [hexSig];
        return true;
    }

    private static async Task<List<string>> ResolveSecretsAsync(
        IServiceProvider serviceProvider,
        WebhookVerificationScheme scheme,
        CancellationToken cancellationToken)
    {
        List<string> secrets = [];
        if (!string.IsNullOrWhiteSpace(scheme.Secret))
        {
            secrets.Add(scheme.Secret);
        }

        if (!string.IsNullOrWhiteSpace(scheme.PreviousSecret))
        {
            secrets.Add(scheme.PreviousSecret);
        }

        if (scheme.SecretResolver is not null)
        {
            string? resolved = await scheme.SecretResolver(serviceProvider, cancellationToken);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                secrets.Add(resolved);
            }
        }

        return secrets;
    }

    private static async Task<(bool Ok, byte[] Payload)> TryReadBoundedBodyAsync(
        HttpRequest request,
        long maxBodyBytes,
        CancellationToken cancellationToken)
    {
        if (request.ContentLength is long contentLength)
        {
            if (contentLength > maxBodyBytes)
            {
                return (false, []);
            }

            if (contentLength == 0)
            {
                return (true, []);
            }
        }

        if (!request.Body.CanSeek)
        {
            request.EnableBuffering(65_536, maxBodyBytes);
        }

        long initialPosition = request.Body.Position;
        if (request.Body.CanSeek)
        {
            request.Body.Position = 0;
        }

        byte[] chunk = ArrayPool<byte>.Shared.Rent(_readChunkSize);
        using MemoryStream buffer = new();
        try
        {
            long total = 0;
            while (true)
            {
                int read = await request.Body.ReadAsync(chunk.AsMemory(0, _readChunkSize), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > maxBodyBytes)
                {
                    return (false, []);
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
            }

            return (true, buffer.ToArray());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
            if (request.Body.CanSeek)
            {
                request.Body.Position = initialPosition;
            }
        }
    }

    private static int ResolveStatusCode(object? result, int currentResponseStatus) =>
        result is IStatusCodeHttpResult statusResult && statusResult.StatusCode.HasValue
            ? statusResult.StatusCode.Value
            : currentResponseStatus;

    private Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult FailVerification(
        Activity? activity,
        ILogger<KernWebhookSignatureEndpointFilter>? logger,
        PathString path,
        string code,
        string title,
        string detail,
        int statusCode)
    {
        RecordMetric(_schemeName, code);
        activity?.SetTag("kern.webhook.outcome", code);
        if (logger is not null)
        {
            LogVerificationRejected(logger, _schemeName, code);
        }

        return CreateProblem(statusCode, title, detail, code, path);
    }

    private static async Task SafeReleaseAsync(
        IIdempotencyStore store,
        string scopeHash,
        Guid ownerToken,
        ILogger<KernWebhookSignatureEndpointFilter>? logger)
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
                LogReplayReleaseFailure(logger, ex.GetType().Name);
            }
        }
    }

    internal static Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult CreateProblem(
        int statusCode,
        string title,
        string detail,
        string code,
        PathString instance) =>
        TypedResults.Problem(
            detail: detail,
            instance: instance.HasValue ? instance.Value : null,
            statusCode: statusCode,
            title: title,
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = code,
            });

    internal static void RecordMetric(string scheme, string outcome)
    {
        TagList tags = new()
        {
            { "kern.webhook.scheme", scheme },
            { "kern.webhook.outcome", outcome },
        };
        KernDiagnostics.WebhooksVerified.Add(1, tags);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Incoming webhook verification rejected for scheme {Scheme} ({Code}).")]
    private static partial void LogVerificationRejected(ILogger logger, string scheme, string code);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Incoming webhook replay rejected for scheme {Scheme} ({State}).")]
    private static partial void LogReplayRejected(ILogger logger, string scheme, string state);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Failed to release webhook replay claim ({ExceptionType}).")]
    private static partial void LogReplayReleaseFailure(ILogger logger, string exceptionType);
}
