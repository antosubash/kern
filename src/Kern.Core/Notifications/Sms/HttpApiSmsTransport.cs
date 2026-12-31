using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Kern.Core.Notifications.Sms;

/// <summary>
/// Production HTTP API <see cref="ISmsTransport"/> powered by <see cref="IHttpClientFactory"/>.
/// Posts JSON <c>{ from, to, body, metadata }</c> with configured authorization headers and redacts all
/// phone numbers, message bodies, and API keys from errors (Rule 14).
/// </summary>
public sealed class HttpApiSmsTransport : ISmsTransport
{
    public const string HttpClientName = "kern.sms.http";

    private readonly KernSmsOptions _options;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _timeProvider;

    public HttpApiSmsTransport(
        KernSmsOptions options,
        IHttpClientFactory httpClientFactory,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(httpClientFactory);

        if (options.HttpEndpoint is null ||
            !options.HttpEndpoint.IsAbsoluteUri ||
            !string.Equals(options.HttpEndpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "KernSmsOptions.HttpEndpoint must be an absolute HTTPS URI to use HttpApiSmsTransport.",
                nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.HttpApiKey))
        {
            throw new ArgumentException(
                "KernSmsOptions.HttpApiKey must be configured to use HttpApiSmsTransport.",
                nameof(options));
        }

        _options = options;
        _httpClientFactory = httpClientFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string Name => KernSmsOptions.HttpApiDriver;

    public async Task<SmsSendResult> SendAsync(SmsMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SmsMessage normalized = KernSmsValidator.ValidateAndNormalizeMessage(message, _options);

        string payloadJson = SerializePayload(normalized);
        HttpClient client = _httpClientFactory.CreateClient(HttpClientName);

        using HttpRequestMessage request = new(HttpMethod.Post, _options.HttpEndpoint)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json"),
        };

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        string authValue = string.IsNullOrWhiteSpace(_options.HttpAuthScheme)
            ? _options.HttpApiKey!
            : $"{_options.HttpAuthScheme} {_options.HttpApiKey}";
        if (!request.Headers.TryAddWithoutValidation(_options.HttpAuthHeader, authValue))
        {
            throw new InvalidOperationException(
                "SMS HTTP transport failed to attach the configured authentication header.");
        }

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_options.Timeout);

        try
        {
            using HttpResponseMessage response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token);

            if (!response.IsSuccessStatusCode)
            {
                // Never echo phone numbers, message bodies, API keys, or response bodies (Rule 14).
                throw new InvalidOperationException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"SMS HTTP transport '{Name}' failed with HTTP {(int)response.StatusCode}."));
            }

            string? messageId = await TryReadMessageIdAsync(response, timeoutCts.Token);
            if (string.IsNullOrWhiteSpace(messageId))
            {
                long timestampMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                messageId = string.Create(
                    CultureInfo.InvariantCulture,
                    $"sms-http-{timestampMs}-{Guid.NewGuid():N}");
            }

            return new SmsSendResult(messageId, Name);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException($"SMS HTTP transport '{Name}' timed out.");
        }
    }

    private static string SerializePayload(SmsMessage message)
    {
        Dictionary<string, object?> payload = new(4, StringComparer.Ordinal)
        {
            ["from"] = message.From,
            ["to"] = message.To,
            ["body"] = message.Body,
            ["metadata"] = message.Metadata,
        };

        return JsonSerializer.Serialize(payload);
    }

    private static async Task<string?> TryReadMessageIdAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        const int maxResponseBytes = 65_536;
        if (response.Content is null)
        {
            return null;
        }

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        byte[] buffer = new byte[maxResponseBytes];
        int totalRead = 0;
        while (totalRead < maxResponseBytes)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(totalRead, maxResponseBytes - totalRead), cancellationToken);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        if (totalRead == 0)
        {
            return null;
        }

        string body = Encoding.UTF8.GetString(buffer, 0, totalRead);
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (doc.RootElement.TryGetProperty("id", out JsonElement idProp) && idProp.ValueKind == JsonValueKind.String)
            {
                return idProp.GetString();
            }

            if (doc.RootElement.TryGetProperty("messageId", out JsonElement camelId) && camelId.ValueKind == JsonValueKind.String)
            {
                return camelId.GetString();
            }

            if (doc.RootElement.TryGetProperty("message_id", out JsonElement snakeId) && snakeId.ValueKind == JsonValueKind.String)
            {
                return snakeId.GetString();
            }

            if (doc.RootElement.TryGetProperty("sid", out JsonElement sidProp) && sidProp.ValueKind == JsonValueKind.String)
            {
                return sidProp.GetString();
            }
        }
        catch (JsonException)
        {
            // Non-JSON 2xx responses are valid; fall back to generated message ID.
        }

        return null;
    }
}
