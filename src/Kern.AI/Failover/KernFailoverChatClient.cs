using System.Diagnostics;
using System.Runtime.CompilerServices;
using Kern.Core.Diagnostics;
using Microsoft.Extensions.AI;

namespace Kern.AI.Failover;

/// <summary>
/// Pairs a redacted provider name with an <see cref="IChatClient"/> instance for ordered failover.
/// </summary>
public sealed record NamedChatClient(string Name, IChatClient Client);

/// <summary>
/// Multi-provider <see cref="IChatClient"/> wrapper that fails over across an ordered list of
/// <see cref="NamedChatClient"/> providers on transient or provider errors while always propagating
/// <see cref="OperationCanceledException"/> and emitting redacted <see cref="KernDiagnostics.AISource"/>
/// telemetry (provider name and outcome only; never prompts, keys, or exception messages).
/// </summary>
public sealed class KernFailoverChatClient : IChatClient
{
    private readonly NamedChatClient[] _providers;
    private readonly bool _disposeInnerClients;
    private int _disposed;

    public KernFailoverChatClient(
        IReadOnlyList<NamedChatClient> providers,
        bool disposeInnerClients = false)
    {
        ArgumentNullException.ThrowIfNull(providers);

        if (providers.Count == 0)
        {
            throw new ArgumentException("At least one chat client provider must be configured.", nameof(providers));
        }

        NamedChatClient[] copy = new NamedChatClient[providers.Count];
        for (int i = 0; i < providers.Count; i++)
        {
            NamedChatClient entry = providers[i];
            if (entry is null)
            {
                throw new ArgumentException($"Provider entry at index {i} cannot be null.", nameof(providers));
            }

            if (string.IsNullOrWhiteSpace(entry.Name))
            {
                throw new ArgumentException($"Provider name at index {i} cannot be blank.", nameof(providers));
            }

            if (entry.Client is null)
            {
                throw new ArgumentException($"Provider client for '{entry.Name}' cannot be null.", nameof(providers));
            }

            copy[i] = entry;
        }

        _providers = copy;
        _disposeInnerClients = disposeInnerClients;
    }

    public IReadOnlyList<string> ProviderNames => Array.ConvertAll(_providers, static p => p.Name);

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(messages);
        cancellationToken.ThrowIfCancellationRequested();

        ChatMessage[] snapshot = [.. messages];
        List<Exception>? failures = null;

        for (int i = 0; i < _providers.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            NamedChatClient provider = _providers[i];
            using Activity? activity = KernDiagnostics.AISource.StartActivity(
                "kern.ai.chat.failover",
                ActivityKind.Client);
            activity?.SetTag("kern.ai.provider", provider.Name);
            activity?.SetTag("kern.ai.attempt", i + 1);

            try
            {
                ChatResponse response = await provider.Client.GetResponseAsync(snapshot, options, cancellationToken);
                activity?.SetTag("kern.ai.outcome", "succeeded");
                return response;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                activity?.SetTag("kern.ai.outcome", "canceled");
                throw;
            }
#pragma warning disable CA1031 // Failover intentionally catches provider failures (including provider timeouts) to fall back to the next provider while propagating caller cancellation.
            catch (Exception ex)
            {
                // Rule 14: never attach exception messages, prompts, or credentials to traces.
                activity?.SetTag("kern.ai.outcome", "failed");
                activity?.SetStatus(ActivityStatusCode.Error);
                failures ??= new List<Exception>(_providers.Length);
                failures.Add(ex);
            }
#pragma warning restore CA1031
        }

        throw new AggregateException(
            $"All {_providers.Length} configured AI chat providers failed.",
            failures!);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(messages);
        cancellationToken.ThrowIfCancellationRequested();

        ChatMessage[] snapshot = [.. messages];
        List<Exception>? failures = null;

        for (int i = 0; i < _providers.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            NamedChatClient provider = _providers[i];
            using Activity? activity = KernDiagnostics.AISource.StartActivity(
                "kern.ai.chat.failover.stream",
                ActivityKind.Client);
            activity?.SetTag("kern.ai.provider", provider.Name);
            activity?.SetTag("kern.ai.attempt", i + 1);

            bool yieldedAny = false;
            bool failedBeforeFirstChunk = false;

            IAsyncEnumerator<ChatResponseUpdate>? enumerator = null;
            try
            {
                try
                {
                    enumerator = provider.Client
                        .GetStreamingResponseAsync(snapshot, options, cancellationToken)
                        .GetAsyncEnumerator(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    activity?.SetTag("kern.ai.outcome", "canceled");
                    throw;
                }
#pragma warning disable CA1031 // Failover intentionally catches provider failures before any chunk is yielded.
                catch (Exception ex)
                {
                    activity?.SetTag("kern.ai.outcome", "failed");
                    activity?.SetStatus(ActivityStatusCode.Error);
                    failures ??= new List<Exception>(_providers.Length);
                    failures.Add(ex);
                    failedBeforeFirstChunk = true;
                }
#pragma warning restore CA1031

                if (failedBeforeFirstChunk || enumerator is null)
                {
                    continue;
                }

                while (true)
                {
                    bool movedNext;
                    try
                    {
                        movedNext = await enumerator.MoveNextAsync();
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        activity?.SetTag("kern.ai.outcome", "canceled");
                        throw;
                    }
#pragma warning disable CA1031 // Failover intentionally catches provider failures before any chunk is yielded; rethrows mid-stream.
                    catch (Exception ex)
                    {
                        activity?.SetTag("kern.ai.outcome", "failed");
                        activity?.SetStatus(ActivityStatusCode.Error);
                        if (yieldedAny)
                        {
                            throw;
                        }

                        failures ??= new List<Exception>(_providers.Length);
                        failures.Add(ex);
                        failedBeforeFirstChunk = true;
                        break;
                    }
#pragma warning restore CA1031

                    if (!movedNext)
                    {
                        activity?.SetTag("kern.ai.outcome", "succeeded");
                        yield break;
                    }

                    yieldedAny = true;
                    yield return enumerator.Current;
                }
            }
            finally
            {
                if (enumerator is not null)
                {
                    await enumerator.DisposeAsync();
                }
            }

            if (!failedBeforeFirstChunk)
            {
                yield break;
            }
        }

        throw new AggregateException(
            $"All {_providers.Length} configured AI chat providers failed.",
            failures!);
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(serviceType);

        if (serviceKey is null && serviceType.IsInstanceOfType(this))
        {
            return this;
        }

        return _providers[0].Client.GetService(serviceType, serviceKey);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_disposeInnerClients)
        {
            foreach (NamedChatClient provider in _providers)
            {
                try
                {
                    provider.Client.Dispose();
                }
#pragma warning disable CA1031 // Dispose must not throw and must attempt to dispose every inner client.
                catch (Exception)
#pragma warning restore CA1031
                {
                }
            }
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
