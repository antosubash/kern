using System.Data;
using System.Data.Common;

namespace Kern.Data.Outbox;

/// <summary>
/// Thread-safe in-memory <see cref="IOutboxStore"/> test fake supporting transactional commit and rollback
/// via <see cref="InMemoryOutboxTransaction"/> so contract tests match PostgreSQL behavior identically.
/// </summary>
public sealed class InMemoryOutboxStore : IOutboxStore
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly KernOutboxOptions _options;
    private readonly Dictionary<long, Entry> _entries = [];
    private readonly HashSet<string> _dedupKeys = new(StringComparer.Ordinal);
    private long _nextId;

    public InMemoryOutboxStore(TimeProvider? timeProvider = null, KernOutboxOptions? options = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _options = options ?? new KernOutboxOptions();
    }

    public string DriverName => "in-memory";

    public InMemoryOutboxTransaction BeginTransaction() => new(this);

    public Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<OutboxEnqueueResult> InsertAsync(
        OutboxEnqueueRequest request,
        DbTransaction? transaction,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernOutboxValidator.ValidateEnqueueRequest(request, _options);

        if (transaction is not null)
        {
            if (transaction is not InMemoryOutboxTransaction inMemoryTransaction
                || !ReferenceEquals(inMemoryTransaction.Store, this))
            {
                throw new ArgumentException(
                    $"InMemoryOutboxStore requires an {nameof(InMemoryOutboxTransaction)} created by this store instance.",
                    nameof(transaction));
            }

            return Task.FromResult(inMemoryTransaction.Stage(request));
        }

        lock (_gate)
        {
            return Task.FromResult(InsertCore(request, _timeProvider.GetUtcNow()));
        }
    }

    public Task<IReadOnlyList<OutboxClaimedMessage>> ClaimBatchAsync(
        int batchSize,
        TimeSpan leaseDuration,
        string workerId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();

        if (batchSize <= 0)
        {
            return Task.FromResult<IReadOnlyList<OutboxClaimedMessage>>([]);
        }

        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            List<Entry> candidates =
            [
                .. _entries.Values
                    .Where(entry => entry.DispatchedAt is null
                        && entry.FailedAt is null
                        && entry.AvailableAt <= now
                        && (entry.ReservedUntil is null || entry.ReservedUntil <= now))
                    .OrderBy(static entry => entry.AvailableAt)
                    .ThenBy(static entry => entry.Id)
                    .Take(batchSize),
            ];

            List<OutboxClaimedMessage> claimed = new(candidates.Count);
            DateTimeOffset reservedUntil = now + leaseDuration;

            foreach (Entry entry in candidates)
            {
                Guid leaseToken = Guid.NewGuid();
                entry.Attempts++;
                entry.LeaseToken = leaseToken;
                entry.ReservedUntil = reservedUntil;
                entry.ReservedBy = workerId;

                claimed.Add(new OutboxClaimedMessage(
                    entry.Id,
                    entry.Kind,
                    entry.PayloadJson,
                    entry.DedupKey,
                    entry.Attempts,
                    entry.MaxAttempts,
                    leaseToken,
                    reservedUntil,
                    entry.CreatedAt));
            }

            return Task.FromResult<IReadOnlyList<OutboxClaimedMessage>>(claimed);
        }
    }

    public Task<bool> AckAsync(long id, Guid leaseToken, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out Entry? entry)
                || entry.LeaseToken != leaseToken
                || entry.DispatchedAt is not null
                || entry.FailedAt is not null)
            {
                return Task.FromResult(false);
            }

            entry.DispatchedAt = _timeProvider.GetUtcNow();
            entry.LeaseToken = null;
            entry.ReservedUntil = null;
            entry.ReservedBy = null;
            entry.LastErrorType = null;
            entry.LastErrorMessage = null;
            return Task.FromResult(true);
        }
    }

    public Task<bool> FailAsync(
        long id,
        Guid leaseToken,
        string errorType,
        string? errorMessage,
        TimeSpan retryDelay,
        bool deadLetter,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorType);
        ArgumentOutOfRangeException.ThrowIfLessThan(retryDelay, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out Entry? entry)
                || entry.LeaseToken != leaseToken
                || entry.DispatchedAt is not null
                || entry.FailedAt is not null)
            {
                return Task.FromResult(false);
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            entry.LeaseToken = null;
            entry.ReservedUntil = null;
            entry.ReservedBy = null;
            entry.LastErrorType = KernOutboxValidator.Truncate(errorType, KernOutboxValidator.MaxErrorTypeLength);
            entry.LastErrorMessage = errorMessage is null
                ? null
                : KernOutboxValidator.Truncate(errorMessage, KernOutboxValidator.MaxErrorMessageLength);

            if (deadLetter)
            {
                entry.FailedAt = now;
            }
            else
            {
                entry.AvailableAt = now + retryDelay;
            }

            return Task.FromResult(true);
        }
    }

    public Task<OutboxStats> GetStatsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            long pending = 0;
            long delayed = 0;
            long reserved = 0;
            long dispatched = 0;
            long deadLettered = 0;

            foreach (Entry entry in _entries.Values)
            {
                if (entry.DispatchedAt is not null)
                {
                    dispatched++;
                }
                else if (entry.FailedAt is not null)
                {
                    deadLettered++;
                }
                else if (entry.ReservedUntil is { } until && until > now)
                {
                    reserved++;
                }
                else if (entry.AvailableAt <= now)
                {
                    pending++;
                }
                else
                {
                    delayed++;
                }
            }

            return Task.FromResult(new OutboxStats(pending, delayed, reserved, dispatched, deadLettered));
        }
    }

    public Task<int> PruneDispatchedAsync(TimeSpan maxAge, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAge, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            DateTimeOffset cutoff = _timeProvider.GetUtcNow() - maxAge;
            List<long> toRemove = [];

            foreach ((long id, Entry entry) in _entries)
            {
                if (entry.DispatchedAt is { } dispatchedAt && dispatchedAt <= cutoff)
                {
                    toRemove.Add(id);
                }
            }

            foreach (long id in toRemove)
            {
                Entry removed = _entries[id];
                _entries.Remove(id);
                if (removed.DedupKey is not null)
                {
                    _dedupKeys.Remove(removed.DedupKey);
                }
            }

            return Task.FromResult(toRemove.Count);
        }
    }

    internal OutboxEnqueueResult StageIntoTransaction(
        OutboxEnqueueRequest request,
        HashSet<string> stagedDedupKeys,
        List<(long ReservedId, OutboxEnqueueRequest Request)> stagedItems)
    {
        lock (_gate)
        {
            if (request.DedupKey is not null
                && (_dedupKeys.Contains(request.DedupKey) || !stagedDedupKeys.Add(request.DedupKey)))
            {
                return new OutboxEnqueueResult(false, null);
            }

            long reservedId = ++_nextId;
            stagedItems.Add((reservedId, request));
            return new OutboxEnqueueResult(true, reservedId);
        }
    }

    internal void CommitStaged(
        List<(long ReservedId, OutboxEnqueueRequest Request)> stagedItems,
        Action? onCommit)
    {
        lock (_gate)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            foreach ((long reservedId, OutboxEnqueueRequest request) in stagedItems)
            {
                if (request.DedupKey is not null && !_dedupKeys.Add(request.DedupKey))
                {
                    continue;
                }

                Entry entry = new(
                    reservedId,
                    request.Kind,
                    request.PayloadJson,
                    request.DedupKey,
                    request.MaxAttempts,
                    now,
                    now + (request.Delay ?? TimeSpan.Zero));

                _entries.Add(reservedId, entry);
            }

            onCommit?.Invoke();
        }
    }

    private OutboxEnqueueResult InsertCore(OutboxEnqueueRequest request, DateTimeOffset now)
    {
        if (request.DedupKey is not null && !_dedupKeys.Add(request.DedupKey))
        {
            return new OutboxEnqueueResult(false, null);
        }

        long id = ++_nextId;
        Entry entry = new(
            id,
            request.Kind,
            request.PayloadJson,
            request.DedupKey,
            request.MaxAttempts,
            now,
            now + (request.Delay ?? TimeSpan.Zero));

        _entries.Add(id, entry);
        return new OutboxEnqueueResult(true, id);
    }

    private sealed class Entry(
        long id,
        string kind,
        string payloadJson,
        string? dedupKey,
        int maxAttempts,
        DateTimeOffset createdAt,
        DateTimeOffset availableAt)
    {
        public long Id { get; } = id;

        public string Kind { get; } = kind;

        public string PayloadJson { get; } = payloadJson;

        public string? DedupKey { get; } = dedupKey;

        public int MaxAttempts { get; } = maxAttempts;

        public DateTimeOffset CreatedAt { get; } = createdAt;

        public int Attempts { get; set; }

        public DateTimeOffset AvailableAt { get; set; } = availableAt;

        public DateTimeOffset? ReservedUntil { get; set; }

        public string? ReservedBy { get; set; }

        public Guid? LeaseToken { get; set; }

        public DateTimeOffset? DispatchedAt { get; set; }

        public DateTimeOffset? FailedAt { get; set; }

        public string? LastErrorType { get; set; }

        public string? LastErrorMessage { get; set; }
    }
}

/// <summary>
/// <see cref="DbTransaction"/> scope for <see cref="InMemoryOutboxStore"/> that buffers inserts until
/// <see cref="Commit"/> / <see cref="CommitAsync"/> and discards them on <see cref="Rollback"/> or disposal.
/// </summary>
public sealed class InMemoryOutboxTransaction : DbTransaction
{
    private readonly List<(long ReservedId, OutboxEnqueueRequest Request)> _staged = [];
    private readonly HashSet<string> _stagedDedupKeys = new(StringComparer.Ordinal);
    private readonly List<Action> _onCommitCallbacks = [];
    private bool _completed;

    internal InMemoryOutboxTransaction(InMemoryOutboxStore store)
    {
        Store = store;
    }

    internal InMemoryOutboxStore Store { get; }

    public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

    protected override DbConnection? DbConnection => null;

    /// <summary>
    /// Registers a synchronous in-memory side effect (such as committing a fake repository row)
    /// to run atomically with the outbox commit.
    /// </summary>
    public void OnCommit(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        EnsureActive();
        _onCommitCallbacks.Add(callback);
    }

    internal OutboxEnqueueResult Stage(OutboxEnqueueRequest request)
    {
        EnsureActive();
        return Store.StageIntoTransaction(request, _stagedDedupKeys, _staged);
    }

    public override void Commit()
    {
        EnsureActive();
        _completed = true;

        Action? combined = _onCommitCallbacks.Count == 0
            ? null
            : () =>
            {
                foreach (Action callback in _onCommitCallbacks)
                {
                    callback();
                }
            };

        Store.CommitStaged(_staged, combined);
        _staged.Clear();
        _stagedDedupKeys.Clear();
        _onCommitCallbacks.Clear();
    }

    public override Task CommitAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        Commit();
        return Task.CompletedTask;
    }

    public override void Rollback()
    {
        if (_completed)
        {
            return;
        }

        _completed = true;
        _staged.Clear();
        _stagedDedupKeys.Clear();
        _onCommitCallbacks.Clear();
    }

    public override Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        Rollback();
        return Task.CompletedTask;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_completed)
        {
            Rollback();
        }

        base.Dispose(disposing);
    }

    private void EnsureActive()
    {
        if (_completed)
        {
            throw new InvalidOperationException("This in-memory outbox transaction has already completed.");
        }
    }
}
