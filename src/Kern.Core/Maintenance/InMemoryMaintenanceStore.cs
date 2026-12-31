namespace Kern.Core.Maintenance;

/// <summary>
/// Process-local <see cref="IMaintenanceStore"/> for local development and unit tests.
/// Uses an instance-scoped lock and injected <see cref="TimeProvider"/> with zero static state (Rule 9).
/// </summary>
public sealed class InMemoryMaintenanceStore : IMaintenanceStore
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _timeProvider;
    private MaintenanceState _state;

    public InMemoryMaintenanceStore(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        _state = MaintenanceState.Disabled(timeProvider.GetUtcNow());
    }

    public string DriverName => "memory";

    public Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<MaintenanceState> GetStateAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult(_state);
        }
    }

    public Task<MaintenanceState> EnableAsync(
        int retryAfterSeconds,
        string? message,
        string? bypassSecretHash,
        bool pauseQueueWorkers,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KernMaintenanceValidation.ValidateRetryAfter(retryAfterSeconds);
        string? normalizedMessage = KernMaintenanceValidation.NormalizeAndValidateMessage(message);
        KernMaintenanceValidation.ValidateSecretHash(bypassSecretHash);

        lock (_gate)
        {
            _state = new MaintenanceState(
                IsEnabled: true,
                RetryAfterSeconds: retryAfterSeconds,
                Message: normalizedMessage,
                BypassSecretHash: bypassSecretHash,
                PauseQueueWorkers: pauseQueueWorkers,
                UpdatedAt: _timeProvider.GetUtcNow());
            return Task.FromResult(_state);
        }
    }

    public Task<MaintenanceState> DisableAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _state = MaintenanceState.Disabled(_timeProvider.GetUtcNow());
            return Task.FromResult(_state);
        }
    }
}
