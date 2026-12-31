using Kern.Core.Events;
using Microsoft.EntityFrameworkCore;

namespace Kern.Data.Events;

/// <summary>
/// Dispatches domain events with EF Core transaction awareness:
/// <see cref="KernEventListenerMode.AtDispatch"/> listeners run immediately inside the active transaction,
/// <see cref="KernEventListenerMode.Queued"/> listeners are staged atomically into <c>IKernOutbox</c> (when installed)
/// or deferred until commit, and <see cref="KernEventListenerMode.Sync"/> listeners run only after commit.
/// </summary>
public interface IKernTransactionalEventDispatcher
{
    Task DispatchInTransactionAsync<TEvent>(
        TEvent @event,
        DbContext dbContext,
        string? dedupKeyPrefix = null,
        CancellationToken cancellationToken = default)
        where TEvent : IKernEvent;
}

/// <summary>
/// Companion bridge implemented by <c>Kern.Jobs</c> to stage queued event listeners into <c>IKernOutbox</c>
/// inside the caller's active EF Core transaction.
/// </summary>
public interface IKernQueuedEventOutboxStager
{
    Task StageAsync(
        KernEventListenerDescriptor descriptor,
        object @event,
        DbContext dbContext,
        string? dedupKey,
        CancellationToken cancellationToken);
}
