using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using Kern.Core.Diagnostics;
using Kern.Core.Webhooks;
using Microsoft.Extensions.Logging;

namespace Kern.Jobs.Webhooks;

/// <summary>
/// Durable queue job payload for delivering a single outgoing webhook attempt.
/// Never carries the endpoint signing secret (Rule 14); the worker loads and decrypts it at delivery time.
/// </summary>
public sealed record WebhookDeliveryJob(
    Guid DeliveryId,
    Guid EndpointId,
    string EventType,
    string PayloadJson,
    int Attempt,
    int MaxAttempts) : IKernJob
{
    public const string JobName = "kern.webhook.deliver";

    public override string ToString() =>
        $"WebhookDeliveryJob {{ DeliveryId = {DeliveryId:D}, EndpointId = {EndpointId:D}, EventType = {EventType}, Attempt = {Attempt}/{MaxAttempts} }}";
}

/// <summary>
/// Executes a single outgoing webhook HTTP delivery attempt via <see cref="IHttpClientFactory"/>
/// (configured with <see cref="WebhookSsrfGuard"/>), signs the request with HMAC-SHA256,
/// records redacted attempt metadata, retries transient failures with exponential backoff,
/// and relies on <see cref="IWebhookStore"/> to auto-disable endpoints after repeated failures.
/// </summary>
public sealed partial class WebhookDeliveryJobHandler : IKernJobHandler<WebhookDeliveryJob>
{
    private readonly IWebhookStore _store;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IKernQueue _queue;
    private readonly KernWebhookOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<WebhookDeliveryJobHandler> _logger;

    public WebhookDeliveryJobHandler(
        IWebhookStore store,
        IHttpClientFactory httpClientFactory,
        IKernQueue queue,
        KernWebhookOptions options,
        TimeProvider timeProvider,
        ILogger<WebhookDeliveryJobHandler> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _store = store;
        _httpClientFactory = httpClientFactory;
        _queue = queue;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public async Task HandleAsync(WebhookDeliveryJob payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);

        await _store.EnsureSchemaAsync(cancellationToken);
        WebhookEndpointWithSecret? endpointWithSecret = await _store.GetEndpointWithSecretAsync(
            payload.EndpointId,
            cancellationToken);

        string endpointHash = WebhookSignature.ComputeTelemetryHash(payload.EndpointId.ToString("N"));
        if (endpointWithSecret is null || !endpointWithSecret.Endpoint.Enabled)
        {
            RecordTelemetry(payload.EventType, endpointHash, "skipped_disabled", statusCode: null, latencyMs: 0);
            LogSkippedDisabled(_logger, endpointHash, payload.EventType);
            return;
        }

        if (!WebhookValidation.TryValidateEndpointUrl(
            endpointWithSecret.Endpoint.Url,
            _options.AllowInsecureHttp,
            out Uri? targetUri,
            out _))
        {
            _ = await _store.RecordAttemptAsync(
                payload.DeliveryId,
                new WebhookDeliveryAttemptResult(
                    StatusCode: null,
                    LatencyMs: 0,
                    Succeeded: false,
                    ErrorType: "insecure_scheme_blocked",
                    DisableEndpointImmediately: true),
                nextAttemptAt: null,
                markTerminalFailure: true,
                _options.AutoDisableThreshold,
                cancellationToken);
            RecordTelemetry(payload.EventType, endpointHash, "blocked_scheme", statusCode: null, latencyMs: 0);
            LogDeliveryBlocked(_logger, endpointHash, payload.EventType, "insecure_scheme_blocked");
            return;
        }

        byte[] payloadBytes = Encoding.UTF8.GetBytes(payload.PayloadJson);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        long timestampUnix = now.ToUnixTimeSeconds();
        string signatureHex = WebhookSignature.ComputeSignatureHex(endpointWithSecret.Secret, timestampUnix, payloadBytes);

        using HttpRequestMessage request = new(HttpMethod.Post, targetUri!)
        {
            Content = new ByteArrayContent(payloadBytes),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        request.Headers.TryAddWithoutValidation(
            WebhookDefaults.SignatureHeaderName,
            WebhookSignature.FormatTimestampedHeader(timestampUnix, signatureHex));
        request.Headers.TryAddWithoutValidation(
            WebhookDefaults.TimestampHeaderName,
            timestampUnix.ToString(CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation(
            WebhookDefaults.DeliveryIdHeaderName,
            payload.DeliveryId.ToString("D", CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation(
            WebhookDefaults.EventHeaderName,
            payload.EventType);

        using Activity? activity = KernDiagnostics.WebhooksSource.StartActivity("kern.webhook.deliver");
        activity?.SetTag("kern.webhook.event", payload.EventType);
        activity?.SetTag("kern.webhook.endpoint_hash", endpointHash);
        activity?.SetTag("kern.webhook.attempt", payload.Attempt);

        long started = _timeProvider.GetTimestamp();
        int? statusCode = null;
        string? errorType = null;
        bool succeeded = false;
        bool retryable = false;
        bool ssrfBlocked = false;

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_options.RequestTimeout);

        try
        {
            HttpClient client = _httpClientFactory.CreateClient(WebhookDefaults.HttpClientName);
            using HttpResponseMessage response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token);

            statusCode = (int)response.StatusCode;
            succeeded = statusCode is >= 200 and < 300;
            if (!succeeded)
            {
                if (statusCode is >= 300 and < 400)
                {
                    errorType = "redirect_blocked";
                    retryable = false;
                }
                else
                {
                    errorType = $"http_{statusCode.Value}";
                    retryable = WebhookValidation.IsRetryableStatusCode(statusCode.Value);
                }
            }
        }
        catch (WebhookSsrfException)
        {
            errorType = "ssrf_blocked";
            ssrfBlocked = true;
        }
        catch (HttpRequestException ex) when (ex.InnerException is WebhookSsrfException)
        {
            errorType = "ssrf_blocked";
            ssrfBlocked = true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            errorType = "timeout";
            retryable = true;
        }
        catch (HttpRequestException ex)
        {
            errorType = WebhookValidation.SanitizeErrorType(ex.GetType().Name) ?? "http_request_error";
            retryable = true;
        }

        double latencyMs = Math.Max(0, _timeProvider.GetElapsedTime(started).TotalMilliseconds);
        activity?.SetTag("kern.webhook.status_class", WebhookValidation.GetStatusClass(statusCode));

        if (succeeded)
        {
            _ = await _store.RecordAttemptAsync(
                payload.DeliveryId,
                new WebhookDeliveryAttemptResult(statusCode, latencyMs, Succeeded: true, ErrorType: null),
                nextAttemptAt: null,
                markTerminalFailure: false,
                _options.AutoDisableThreshold,
                cancellationToken);

            activity?.SetTag("kern.webhook.outcome", "ok");
            activity?.SetStatus(ActivityStatusCode.Ok);
            RecordTelemetry(payload.EventType, endpointHash, "ok", statusCode, latencyMs);
            LogDelivered(_logger, endpointHash, payload.EventType, statusCode ?? 0, payload.Attempt);
            return;
        }

        bool canRetry = !ssrfBlocked && retryable && payload.Attempt < payload.MaxAttempts;
        TimeSpan? retryDelay = canRetry
            ? WebhookValidation.CalculateBackoff(payload.Attempt, _options.InitialBackoff, _options.MaxBackoff)
            : null;
        DateTimeOffset? nextAttemptAt = retryDelay.HasValue
            ? _timeProvider.GetUtcNow().Add(retryDelay.Value)
            : null;

        WebhookDeliveryRecord? updated = await _store.RecordAttemptAsync(
            payload.DeliveryId,
            new WebhookDeliveryAttemptResult(
                statusCode,
                latencyMs,
                Succeeded: false,
                ErrorType: errorType,
                DisableEndpointImmediately: ssrfBlocked),
            nextAttemptAt,
            markTerminalFailure: !canRetry,
            _options.AutoDisableThreshold,
            cancellationToken);

        string outcome = ssrfBlocked
            ? "ssrf_blocked"
            : updated?.Status == WebhookDeliveryStatus.Disabled
                ? "endpoint_disabled"
                : canRetry
                    ? "retrying"
                    : "failed";

        activity?.SetTag("kern.webhook.outcome", outcome);
        activity?.SetStatus(ActivityStatusCode.Error);
        RecordTelemetry(payload.EventType, endpointHash, outcome, statusCode, latencyMs);

        if (ssrfBlocked)
        {
            LogDeliveryBlocked(_logger, endpointHash, payload.EventType, errorType ?? "ssrf_blocked");
            return;
        }

        LogDeliveryFailed(_logger, endpointHash, payload.EventType, outcome, errorType ?? "unknown", payload.Attempt, payload.MaxAttempts);

        if (canRetry && updated?.Status == WebhookDeliveryStatus.Retrying && retryDelay.HasValue)
        {
            int nextAttempt = payload.Attempt + 1;
            _ = await _queue.DispatchAsync(
                payload with { Attempt = nextAttempt },
                new KernDispatchOptions
                {
                    Queue = _options.Queue,
                    Delay = retryDelay.Value,
                    DeduplicationKey = $"webhook:{payload.DeliveryId:N}:attempt:{nextAttempt}",
                },
                cancellationToken);
        }
    }

    private static void RecordTelemetry(
        string eventType,
        string endpointHash,
        string outcome,
        int? statusCode,
        double latencyMs)
    {
        TagList tags = new()
        {
            { "kern.webhook.event", eventType },
            { "kern.webhook.endpoint_hash", endpointHash },
            { "kern.webhook.outcome", outcome },
            { "kern.webhook.status_class", WebhookValidation.GetStatusClass(statusCode) },
        };
        KernDiagnostics.WebhooksDelivered.Add(1, tags);
        if (latencyMs > 0 || statusCode.HasValue)
        {
            KernDiagnostics.WebhookDeliveryDurationMs.Record(latencyMs, tags);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Webhook delivered to endpoint hash {EndpointHash} for event {EventType} with status {StatusCode} (attempt {Attempt}).")]
    private static partial void LogDelivered(ILogger logger, string endpointHash, string eventType, int statusCode, int attempt);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Webhook delivery skipped for disabled or deleted endpoint hash {EndpointHash} (event {EventType}).")]
    private static partial void LogSkippedDisabled(ILogger logger, string endpointHash, string eventType);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Webhook delivery blocked for endpoint hash {EndpointHash} on event {EventType} ({Reason}).")]
    private static partial void LogDeliveryBlocked(ILogger logger, string endpointHash, string eventType, string reason);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Webhook delivery failed for endpoint hash {EndpointHash} on event {EventType}: {Outcome} ({ErrorType}, attempt {Attempt}/{MaxAttempts}).")]
    private static partial void LogDeliveryFailed(ILogger logger, string endpointHash, string eventType, string outcome, string errorType, int attempt, int maxAttempts);
}
