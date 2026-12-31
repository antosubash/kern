using System.Text;
using Kern.Realtime;
using Microsoft.Extensions.AI;

namespace Kern.AI.Streaming;

/// <summary>
/// Summary returned after streaming an AI chat completion to a realtime broadcast channel.
/// </summary>
public sealed record KernAIRealtimeStreamResult(string StreamId, int ChunkCount, string FullText);

/// <summary>
/// Realtime payload broadcast for each streamed AI delta chunk.
/// </summary>
public sealed record KernAIRealtimeChunkEvent(string StreamId, int Sequence, string Delta, string? FinishReason = null);

/// <summary>
/// Realtime payload broadcast once an AI chat stream completes.
/// </summary>
public sealed record KernAIRealtimeCompletedEvent(string StreamId, int ChunkCount, bool Completed);

/// <summary>
/// Bridges <see cref="IChatClient.GetStreamingResponseAsync"/> chunks onto a Kern realtime channel
/// via <see cref="IKernBroadcaster"/> with monotonic sequence numbers and a completion marker.
/// </summary>
public static class KernAIRealtimeBridge
{
    public const string DeltaEventName = "ai.stream.delta";
    public const string CompletedEventName = "ai.stream.completed";

    public static Task<KernAIRealtimeStreamResult> StreamToChannelAsync(
        this IChatClient chatClient,
        IKernBroadcaster broadcaster,
        string channel,
        string prompt,
        ChatOptions? options = null,
        string? streamId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chatClient);
        ArgumentNullException.ThrowIfNull(broadcaster);
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);

        return StreamToChannelAsync(
            chatClient,
            broadcaster,
            channel,
            [new ChatMessage(ChatRole.User, prompt)],
            options,
            streamId,
            cancellationToken);
    }

    public static async Task<KernAIRealtimeStreamResult> StreamToChannelAsync(
        this IChatClient chatClient,
        IKernBroadcaster broadcaster,
        string channel,
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        string? streamId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chatClient);
        ArgumentNullException.ThrowIfNull(broadcaster);
        ArgumentException.ThrowIfNullOrWhiteSpace(channel);
        ArgumentNullException.ThrowIfNull(messages);

        string effectiveStreamId = string.IsNullOrWhiteSpace(streamId)
            ? Guid.NewGuid().ToString("N")
            : streamId;

        StringBuilder fullText = new();
        int sequence = 0;

        await foreach (ChatResponseUpdate update in chatClient
            .GetStreamingResponseAsync(messages, options, cancellationToken)
            .WithCancellation(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            string delta = update.Text ?? string.Empty;
            string? finishReason = update.FinishReason?.Value;
            if (delta.Length == 0 && finishReason is null)
            {
                continue;
            }

            sequence++;
            if (delta.Length > 0)
            {
                fullText.Append(delta);
            }

            await broadcaster.BroadcastAsync(
                channel,
                DeltaEventName,
                new KernAIRealtimeChunkEvent(effectiveStreamId, sequence, delta, finishReason),
                cancellationToken);
        }

        await broadcaster.BroadcastAsync(
            channel,
            CompletedEventName,
            new KernAIRealtimeCompletedEvent(effectiveStreamId, sequence, Completed: true),
            cancellationToken);

        return new KernAIRealtimeStreamResult(effectiveStreamId, sequence, fullText.ToString());
    }
}
