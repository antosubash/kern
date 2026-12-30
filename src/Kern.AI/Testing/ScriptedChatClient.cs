using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Kern.AI.Testing;

public sealed class ScriptedChatClient : IChatClient
{
    private readonly Lock _gate = new();
    private readonly Queue<Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse>> _responses = new();
    private readonly List<IReadOnlyList<ChatMessage>> _recordedCalls = [];

    public int CallCount
    {
        get
        {
            lock (_gate)
            {
                return _recordedCalls.Count;
            }
        }
    }

    public IReadOnlyList<IReadOnlyList<ChatMessage>> RecordedCalls
    {
        get
        {
            lock (_gate)
            {
                return [.. _recordedCalls];
            }
        }
    }

    public ScriptedChatClient EnqueueText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return EnqueueResponse(new ChatResponse(new ChatMessage(ChatRole.Assistant, text)));
    }

    public ScriptedChatClient EnqueueResponse(ChatResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return EnqueueResponse((_, _) => response);
    }

    public ScriptedChatClient EnqueueResponse(Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);

        lock (_gate)
        {
            _responses.Enqueue(factory);
        }

        return this;
    }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        cancellationToken.ThrowIfCancellationRequested();

        ChatMessage[] copy = [.. messages];
        IReadOnlyList<ChatMessage> snapshot = Array.AsReadOnly(copy);
        Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse> factory;

        lock (_gate)
        {
            _recordedCalls.Add(snapshot);
            if (!_responses.TryDequeue(out factory!))
            {
                throw new InvalidOperationException(
                    $"ScriptedChatClient has no queued response for call #{_recordedCalls.Count}.");
            }
        }

        return Task.FromResult(factory(snapshot, options));
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ChatResponse response = await GetResponseAsync(messages, options, cancellationToken);

        foreach (ChatResponseUpdate update in response.ToChatResponseUpdates())
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;
    }

    public void Dispose()
    {
    }
}
