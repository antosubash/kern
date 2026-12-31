using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Kern.Data.Events;

/// <summary>
/// Per-host EF Core <see cref="DbTransactionInterceptor"/> that holds post-commit domain event callbacks
/// keyed by the active <see cref="DbTransaction"/> instance, executing them only after commit and discarding
/// them on rollback or failure.
/// </summary>
public sealed partial class KernTransactionEventsInterceptor : DbTransactionInterceptor
{
    private readonly ConditionalWeakTable<DbTransaction, List<PendingPostCommitCallback>> _pending = new();
    private readonly Lock _sync = new();
    private readonly ILogger<KernTransactionEventsInterceptor> _logger;

    public KernTransactionEventsInterceptor(ILogger<KernTransactionEventsInterceptor> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
    }

    public void EnqueueAfterCommit(
        DbTransaction transaction,
        string eventName,
        string listenerName,
        Func<CancellationToken, Task> callback)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
        ArgumentException.ThrowIfNullOrWhiteSpace(listenerName);
        ArgumentNullException.ThrowIfNull(callback);

        lock (_sync)
        {
            List<PendingPostCommitCallback> list = _pending.GetOrCreateValue(transaction);
            list.Add(new PendingPostCommitCallback(eventName, listenerName, callback));
        }
    }

    public override DbTransaction TransactionStarted(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result)
    {
        _ = TakePending(result);
        return result;
    }

    public override ValueTask<DbTransaction> TransactionStartedAsync(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result,
        CancellationToken cancellationToken = default)
    {
        _ = TakePending(result);
        return ValueTask.FromResult(result);
    }

    public override DbTransaction TransactionUsed(
        DbConnection connection,
        TransactionEventData eventData,
        DbTransaction result)
    {
        _ = TakePending(result);
        return result;
    }

    public override ValueTask<DbTransaction> TransactionUsedAsync(
        DbConnection connection,
        TransactionEventData eventData,
        DbTransaction result,
        CancellationToken cancellationToken = default)
    {
        _ = TakePending(result);
        return ValueTask.FromResult(result);
    }

    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
    {
        List<PendingPostCommitCallback>? callbacks = TakePending(transaction);
        if (callbacks is { Count: > 0 })
        {
            throw new InvalidOperationException(
                "Synchronous DbTransaction.Commit() is not supported when post-commit domain event listeners are pending; use CommitAsync().");
        }
    }

    public override async Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        List<PendingPostCommitCallback>? callbacks = TakePending(transaction);
        if (callbacks is null || callbacks.Count == 0)
        {
            return;
        }

        foreach (PendingPostCommitCallback item in callbacks)
        {
            try
            {
                await item.Callback(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // Transaction already committed; isolate post-commit listener failures and continue remaining listeners.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogPostCommitListenerFailed(_logger, item.EventName, item.ListenerName, ex.GetType().Name);
            }
        }
    }

    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) =>
        _ = TakePending(transaction);

    public override Task TransactionRolledBackAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        _ = TakePending(transaction);
        return Task.CompletedTask;
    }

    public override void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData) =>
        _ = TakePending(transaction);

    public override Task TransactionFailedAsync(
        DbTransaction transaction,
        TransactionErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        _ = TakePending(transaction);
        return Task.CompletedTask;
    }

    private List<PendingPostCommitCallback>? TakePending(DbTransaction transaction)
    {
        lock (_sync)
        {
            if (!_pending.TryGetValue(transaction, out List<PendingPostCommitCallback>? list))
            {
                return null;
            }

            _pending.Remove(transaction);
            return list;
        }
    }

    [LoggerMessage(
        EventId = 17001,
        Level = LogLevel.Error,
        Message = "Post-commit event listener {ListenerName} failed for {EventName} with {ExceptionType}.")]
    private static partial void LogPostCommitListenerFailed(
        ILogger logger,
        string eventName,
        string listenerName,
        string exceptionType);

    private sealed record PendingPostCommitCallback(
        string EventName,
        string ListenerName,
        Func<CancellationToken, Task> Callback);
}
