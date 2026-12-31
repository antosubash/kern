using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Kern.Mail.Transports;

/// <summary>
/// Production HTTP API <see cref="IMailTransport"/> powered by <see cref="IHttpClientFactory"/>,
/// supporting generic JSON endpoints as well as Resend and Postmark payloads.
/// </summary>
public sealed class HttpApiMailTransport : IMailTransport
{
    private readonly KernMailOptions _options;
    private readonly KernHttpMailOptions _http;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _timeProvider;

    public HttpApiMailTransport(
        KernMailOptions options,
        IHttpClientFactory httpClientFactory,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        if (options.HttpApi is null)
        {
            throw new ArgumentException("KernMailOptions.HttpApi must be configured to use HttpApiMailTransport.", nameof(options));
        }

        _options = options;
        _http = options.HttpApi;
        _httpClientFactory = httpClientFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string TransportName => _http.Provider switch
    {
        KernHttpMailProvider.Resend => "http-resend",
        KernHttpMailProvider.Postmark => "http-postmark",
        _ => "http",
    };

    public async Task<MailSendResult> SendAsync(KernMailMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernMailMessage normalized = KernMailValidator.ValidateAndNormalizeMessage(message, _options);

        string payloadJson = SerializePayload(normalized, _http.Provider);

        HttpClient client = _httpClientFactory.CreateClient(_http.HttpClientName);
        using HttpRequestMessage request = new(HttpMethod.Post, _http.Endpoint)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json"),
        };

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        string authValue = string.IsNullOrWhiteSpace(_http.AuthHeaderPrefix)
            ? _http.ApiKey!
            : $"{_http.AuthHeaderPrefix} {_http.ApiKey}";
        request.Headers.TryAddWithoutValidation(_http.AuthHeaderName, authValue);

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_http.Timeout);

        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
        if (!response.IsSuccessStatusCode)
        {
            // Never echo API keys, response bodies (which may reflect recipient addresses), or full URLs (Rule 14).
            throw new HttpRequestException(
                $"Mail HTTP transport '{TransportName}' failed with HTTP {(int)response.StatusCode}.",
                inner: null,
                statusCode: response.StatusCode);
        }

        string? messageId = await TryReadMessageIdAsync(response, timeoutCts.Token);
        return new MailSendResult(messageId, TransportName, _timeProvider.GetUtcNow());
    }

    public async Task CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        HttpClient client = _httpClientFactory.CreateClient(_http.HttpClientName);
        // Intentionally omit API key / Authorization headers during readiness probes (Rule 14).
        using HttpRequestMessage request = new(HttpMethod.Head, _http.Endpoint);

        TimeSpan probeTimeout = _http.Timeout < TimeSpan.FromSeconds(5)
            ? _http.Timeout
            : TimeSpan.FromSeconds(5);
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(probeTimeout);

        try
        {
            using HttpResponseMessage response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token);

            // Any non-5xx response (including 401/403/404/405) proves TCP/TLS reachability without sending mail.
            if ((int)response.StatusCode >= 500)
            {
                throw new HttpRequestException(
                    $"Mail HTTP transport '{TransportName}' health check failed with HTTP {(int)response.StatusCode}.",
                    inner: null,
                    statusCode: response.StatusCode);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException($"Mail HTTP transport '{TransportName}' health check timed out.");
        }
    }

    private static string SerializePayload(KernMailMessage message, KernHttpMailProvider provider)
    {
        return provider switch
        {
            KernHttpMailProvider.Postmark => SerializePostmarkPayload(message),
            _ => SerializeResendOrGenericPayload(message),
        };
    }

    private static string SerializeResendOrGenericPayload(KernMailMessage message)
    {
        Dictionary<string, object?> payload = new()
        {
            ["from"] = FormatAddress(message.From!),
            ["to"] = message.To.Select(FormatAddress).ToArray(),
            ["subject"] = message.Subject,
        };

        if (message.Cc.Count > 0)
        {
            payload["cc"] = message.Cc.Select(FormatAddress).ToArray();
        }

        if (message.Bcc.Count > 0)
        {
            payload["bcc"] = message.Bcc.Select(FormatAddress).ToArray();
        }

        if (message.ReplyTo is not null)
        {
            payload["reply_to"] = FormatAddress(message.ReplyTo);
        }

        if (!string.IsNullOrWhiteSpace(message.HtmlBody))
        {
            payload["html"] = message.HtmlBody;
        }

        if (!string.IsNullOrWhiteSpace(message.TextBody))
        {
            payload["text"] = message.TextBody;
        }

        if (message.Headers is { Count: > 0 })
        {
            payload["headers"] = message.Headers;
        }

        if (message.Attachments is { Count: > 0 })
        {
            payload["attachments"] = message.Attachments.Select(static attachment => new
            {
                filename = attachment.FileName,
                content_type = attachment.ContentType,
                content = attachment.ContentBase64,
            }).ToArray();
        }

        return JsonSerializer.Serialize(payload);
    }

    private static string SerializePostmarkPayload(KernMailMessage message)
    {
        Dictionary<string, object?> payload = new()
        {
            ["From"] = FormatAddress(message.From!),
            ["To"] = string.Join(", ", message.To.Select(FormatAddress)),
            ["Subject"] = message.Subject,
        };

        if (message.Cc.Count > 0)
        {
            payload["Cc"] = string.Join(", ", message.Cc.Select(FormatAddress));
        }

        if (message.Bcc.Count > 0)
        {
            payload["Bcc"] = string.Join(", ", message.Bcc.Select(FormatAddress));
        }

        if (message.ReplyTo is not null)
        {
            payload["ReplyTo"] = FormatAddress(message.ReplyTo);
        }

        if (!string.IsNullOrWhiteSpace(message.HtmlBody))
        {
            payload["HtmlBody"] = message.HtmlBody;
        }

        if (!string.IsNullOrWhiteSpace(message.TextBody))
        {
            payload["TextBody"] = message.TextBody;
        }

        if (message.Headers is { Count: > 0 })
        {
            payload["Headers"] = message.Headers.Select(static pair => new
            {
                Name = pair.Key,
                Value = pair.Value,
            }).ToArray();
        }

        if (message.Attachments is { Count: > 0 })
        {
            payload["Attachments"] = message.Attachments.Select(static attachment => new
            {
                Name = attachment.FileName,
                ContentType = attachment.ContentType,
                Content = attachment.ContentBase64,
            }).ToArray();
        }

        return JsonSerializer.Serialize(payload);
    }

    private static string FormatAddress(KernMailAddress address)
    {
        if (string.IsNullOrWhiteSpace(address.DisplayName))
        {
            return address.Address;
        }

        string escaped = address.DisplayName
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
        return string.Create(CultureInfo.InvariantCulture, $"\"{escaped}\" <{address.Address}>");
    }

    private static async Task<string?> TryReadMessageIdAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content is null)
        {
            return null;
        }

        string body = await response.Content.ReadAsStringAsync(cancellationToken);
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

            if (doc.RootElement.TryGetProperty("MessageID", out JsonElement postmarkId) && postmarkId.ValueKind == JsonValueKind.String)
            {
                return postmarkId.GetString();
            }

            if (doc.RootElement.TryGetProperty("messageId", out JsonElement camelId) && camelId.ValueKind == JsonValueKind.String)
            {
                return camelId.GetString();
            }
        }
        catch (JsonException)
        {
            // Non-JSON 2xx responses are valid; simply omit message ID.
        }

        return null;
    }
}
