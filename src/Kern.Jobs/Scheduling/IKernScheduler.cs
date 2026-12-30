namespace Kern.Jobs.Scheduling;

public interface IKernScheduler
{
    Task SyncAsync(CancellationToken cancellationToken = default);

    Task<int> TickOnceAsync(CancellationToken cancellationToken = default);

    Task<ScheduleTriggerResult> TriggerAsync(string name, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ScheduleState>> ListAsync(CancellationToken cancellationToken = default);
}
