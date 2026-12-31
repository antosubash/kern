using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;

namespace Kern.AI.Streaming;

/// <summary>
/// A single JSON-serialized chunk emitted over Server-Sent Events for an AI chat stream.
/// </summary>
public sealed record KernAIStreamChunk(int Sequence, string Delta, string? FinishReason = null);

/// <summary>
/// HTTP Server-Sent Events (<c>text/event-stream</c>) <see cref="IResult"/> helpers for streaming
/// <see cref="IChatClient.GetStreamingResponseAsync"/> responses.
/// </summary>
public static class KernAIStreamingResults
{
    private static readonly JsonSerializerOptions _defaultJsonOptions = new(JsonSerializerDefaults.Web);

    public static IResult StreamChat(
        IChatClient chatClient,
        string prompt,
        ChatOptions? options = null,
        JsonSerializerOptions? jsonOptions = null)
    {
        ArgumentNullException.ThrowIfNull(chatClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);

        return StreamChat(chatClient, [new ChatMessage(ChatRole.User, prompt)], options, jsonOptions);
    }

    public static IResult StreamChat(
        IChatClient chatClient,
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        JsonSerializerOptions? jsonOptions = null)
    {
        ArgumentNullException.ThrowIfNull(chatClient);
        ArgumentNullException.ThrowIfNull(messages);

        ChatMessage[] snapshot = [.. messages];
        return new KernAISseResult(
            ct => chatClient.GetStreamingResponseAsync(snapshot, options, ct),
            jsonOptions ?? _defaultJsonOptions);
    }

    public static IResult StreamUpdates(
        IAsyncEnumerable<ChatResponseUpdate> updates,
        JsonSerializerOptions? jsonOptions = null)
    {
        ArgumentNullException.ThrowIfNull(updates);

        return new KernAISseResult(
            _ => updates,
            jsonOptions ?? _defaultJsonOptions);
    }

    private sealed class KernAISseResult : IResult
    {
        private static readonly byte[] _dataPrefix = "data: "u8.ToArray();
        private static readonly byte[] _frameSuffix = "\n\n"u8.ToArray();
        private static readonly byte[] _doneFrame = "data: [DONE]\n\n"u8.ToArray();

        private readonly Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> _streamFactory;
        private readonly JsonSerializerOptions _jsonOptions;

        public KernAISseResult(
            Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> streamFactory,
            JsonSerializerOptions jsonOptions)
        {
            _streamFactory = streamFactory;
            _jsonOptions = jsonOptions;
        }

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);

            if (_jsonOptions.WriteIndented)
            {
                throw new ArgumentException("SSE streaming requires non-indented JSON serializer options.", nameof(httpContext));
            }

            CancellationToken ct = httpContext.RequestAborted;
            HttpResponse response = httpContext.Response;

            httpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();

            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = "text/event-stream; charset=utf-8";
            response.Headers.CacheControl = "no-cache";
            response.Headers["X-Accel-Buffering"] = "no";
            response.Headers.XContentTypeOptions = "nosniff";

            Stream body = response.Body;
            int sequence = 0;

            await foreach (ChatResponseUpdate update in _streamFactory(ct).WithCancellation(ct))
            {
                ct.ThrowIfCancellationRequested();

                string delta = update.Text ?? string.Empty;
                string? finishReason = update.FinishReason?.Value;
                if (delta.Length == 0 && finishReason is null)
                {
                    continue;
                }

                sequence++;
                KernAIStreamChunk chunk = new(sequence, delta, finishReason);
                byte[] payload = JsonSerializer.SerializeToUtf8Bytes(chunk, _jsonOptions);

                await body.WriteAsync(_dataPrefix, ct);
                await body.WriteAsync(payload, ct);
                await body.WriteAsync(_frameSuffix, ct);
                await body.FlushAsync(ct);
            }

            await body.WriteAsync(_doneFrame, ct);
            await body.FlushAsync(ct);
        }
    }
}
