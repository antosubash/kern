namespace Kern.Core.Maintenance;

/// <summary>
/// Application-facing service for reading and toggling cluster-wide maintenance mode with
/// zero-allocation fast-path local caching and immediate local invalidation on mutations.
/// </summary>
public interface IKernMaintenanceService
{
    string DriverName { get; }

    ValueTask<MaintenanceState> GetStateAsync(CancellationToken cancellationToken = default);

    Task<MaintenanceState> EnableAsync(MaintenanceEnableRequest request, CancellationToken cancellationToken = default);

    Task<MaintenanceState> DisableAsync(CancellationToken cancellationToken = default);

    void InvalidateLocalCache();
}

/// <summary>
/// Default <see cref="IKernMaintenanceService"/> backed by <see cref="IMaintenanceStore"/> and
/// an instance-scoped TTL cache (zero static mutable state — Rule 9).
/// </summary>
public sealed class KernMaintenanceService : IKernMaintenanceService, IDisposable
{
    private readonly IMaintenanceStore _store;
    private readonly KernMaintenanceOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private CachedMaintenanceState? _cached;
    private int _schemaEnsured;
    private int _disposed;

    public KernMaintenanceService(
        IMaintenanceStore store,
        KernMaintenanceOptions options,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _store = store;
        _options = options;
        _timeProvider = timeProvider;
    }

    public string DriverName => _store.DriverName;

    public ValueTask<MaintenanceState> GetStateAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        TimeSpan ttl = _options.CacheTtl;
        if (ttl > TimeSpan.Zero)
        {
            CachedMaintenanceState? snapshot = Volatile.Read(ref _cached);
            if (snapshot is not null && _timeProvider.GetElapsedTime(snapshot.CapturedTimestamp) < ttl)
            {
                return ValueTask.FromResult(snapshot.State);
            }
        }

        return new ValueTask<MaintenanceState>(RefreshStateAsync(cancellationToken));
    }

    public async Task<MaintenanceState> EnableAsync(
        MaintenanceEnableRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        KernMaintenanceValidation.ValidateRetryAfter(request.RetryAfterSeconds);
        string? normalizedMessage = KernMaintenanceValidation.NormalizeAndValidateMessage(request.Message);
        string? secretHash = request.BypassSecret is null
            ? null
            : KernMaintenanceValidation.ComputeSecretHash(request.BypassSecret);

        await EnsureSchemaOnceAsync(cancellationToken);
        MaintenanceState state = await _store.EnableAsync(
            request.RetryAfterSeconds,
            normalizedMessage,
            secretHash,
            request.PauseQueueWorkers,
            cancellationToken);

        UpdateLocalCache(state);
        return state;
    }

    public async Task<MaintenanceState> DisableAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        await EnsureSchemaOnceAsync(cancellationToken);
        MaintenanceState state = await _store.DisableAsync(cancellationToken);

        UpdateLocalCache(state);
        return state;
    }

    public void InvalidateLocalCache() => Volatile.Write(ref _cached, null);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _refreshLock.Dispose();
        }
    }

    private async Task<MaintenanceState> RefreshStateAsync(CancellationToken cancellationToken)
    {
        TimeSpan ttl = _options.CacheTtl;
        if (ttl == TimeSpan.Zero)
        {
            await EnsureSchemaOnceAsync(cancellationToken);
            return await _store.GetStateAsync(cancellationToken);
        }

        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            CachedMaintenanceState? existing = Volatile.Read(ref _cached);
            if (existing is not null && _timeProvider.GetElapsedTime(existing.CapturedTimestamp) < ttl)
            {
                return existing.State;
            }

            await EnsureSchemaOnceAsync(cancellationToken);
            MaintenanceState state = await _store.GetStateAsync(cancellationToken);
            UpdateLocalCache(state);
            return state;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task EnsureSchemaOnceAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _schemaEnsured) != 0)
        {
            return;
        }

        await _store.EnsureSchemaAsync(cancellationToken);
        Volatile.Write(ref _schemaEnsured, 1);
    }

    private void UpdateLocalCache(MaintenanceState state)
    {
        if (_options.CacheTtl > TimeSpan.Zero)
        {
            Volatile.Write(ref _cached, new CachedMaintenanceState(state, _timeProvider.GetTimestamp()));
        }
        else
        {
            Volatile.Write(ref _cached, null);
        }
    }

    private sealed class CachedMaintenanceState(MaintenanceState state, long capturedTimestamp)
    {
        public MaintenanceState State { get; } = state;

        public long CapturedTimestamp { get; } = capturedTimestamp;
    }
}
