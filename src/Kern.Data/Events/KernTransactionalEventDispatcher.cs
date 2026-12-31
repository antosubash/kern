using System.Data.Common;
using System.Globalization;
using Kern.Core.Events;
using Kern.Data.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Data.Events;

/// <summary>
/// Default <see cref="IKernTransactionalEventDispatcher"/> combining immediate at-dispatch execution,
/// atomic <see cref="IKernOutbox"/> staging for queued listeners, and post-commit deferral for sync listeners.
/// </summary>
public sealed class KernTransactionalEventDispatcher : IKernTransactionalEventDispatcher
{
    private readonly KernEventRegistry _registry;
    private readonly IServiceProvider _services;
    private readonly KernTransactionEventsInterceptor _transactionInterceptor;
    private readonly IKernQueuedEventOutboxStager? _outboxStager;
    private readonly IKernOutbox? _outbox;
    private readonly IKernEventDispatchInterceptor? _testInterceptor;

    public KernTransactionalEventDispatcher(
        KernEventRegistry registry,
        IServiceProvider services,
        KernTransactionEventsInterceptor transactionInterceptor,
        IKernQueuedEventOutboxStager? outboxStager = null,
        IKernOutbox? outbox = null,
        IKernEventDispatchInterceptor? testInterceptor = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(transactionInterceptor);

        _registry = registry;
        _services = services;
        _transactionInterceptor = transactionInterceptor;
        _outboxStager = outboxStager;
        _outbox = outbox;
        _testInterceptor = testInterceptor;
    }

    public async Task DispatchInTransactionAsync<TEvent>(
        TEvent @event,
        DbContext dbContext,
        string? dedupKeyPrefix = null,
        CancellationToken cancellationToken = default)
        where TEvent : IKernEvent
    {
        ArgumentNullException.ThrowIfNull(@event);
        ArgumentNullException.ThrowIfNull(dbContext);

        if (dedupKeyPrefix is not null && string.IsNullOrWhiteSpace(dedupKeyPrefix))
        {
            throw new ArgumentException("Deduplication key prefix must not be empty or whitespace when specified.", nameof(dedupKeyPrefix));
        }

        if (_testInterceptor is not null && _testInterceptor.ShouldSuppress(@event))
        {
            return;
        }

        Type runtimeType = @event.GetType();
        IReadOnlyList<KernEventListenerDescriptor> listeners = _registry.GetListeners(runtimeType);
        if (listeners.Count == 0)
        {
            return;
        }

        string eventName = KernEventsOptions.FormatTypeName(runtimeType);
        IDbContextTransaction? currentTransaction = dbContext.Database.CurrentTransaction;

        if (currentTransaction is null)
        {
            for (int index = 0; index < listeners.Count; index++)
            {
                await KernEventDispatcher.ExecuteListenerAsync(
                    listeners[index],
                    eventName,
                    @event,
                    _services,
                    cancellationToken);
            }

            return;
        }

        DbTransaction dbTransaction = currentTransaction.GetDbTransaction();

        for (int index = 0; index < listeners.Count; index++)
        {
            KernEventListenerDescriptor listener = listeners[index];

            if (listener.Mode == KernEventListenerMode.AtDispatch)
            {
                await KernEventDispatcher.ExecuteListenerAsync(
                    listener,
                    eventName,
                    @event,
                    _services,
                    cancellationToken);
                continue;
            }

            if (listener.Mode == KernEventListenerMode.Queued &&
                _outboxStager is not null &&
                _outbox is not null)
            {
                string? dedupKey = BuildOutboxDedupKey(dedupKeyPrefix, eventName, listener.ListenerName, index);
                await _outboxStager.StageAsync(listener, @event, dbContext, dedupKey, cancellationToken);
                continue;
            }

            IServiceProvider capturedServices = _services;
            KernEventListenerDescriptor capturedListener = listener;
            object capturedEvent = @event;
            _transactionInterceptor.EnqueueAfterCommit(
                dbTransaction,
                eventName,
                capturedListener.ListenerName,
                token => KernEventDispatcher.ExecuteListenerAsync(
                    capturedListener,
                    eventName,
                    capturedEvent,
                    capturedServices,
                    token));
        }
    }

    private static string? BuildOutboxDedupKey(
        string? dedupKeyPrefix,
        string eventName,
        string listenerName,
        int index)
    {
        if (dedupKeyPrefix is null)
        {
            return null;
        }

        string composed = string.Format(
            CultureInfo.InvariantCulture,
            "{0}:{1}:{2}:{3}",
            dedupKeyPrefix,
            eventName,
            listenerName,
            index);

        if (composed.Length <= 256)
        {
            return composed;
        }

        byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(composed));
        return $"evt:{Convert.ToHexStringLower(hash)}";
    }
}
