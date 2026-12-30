namespace Kern.Jobs.Scheduling;

public sealed record KernScheduleRegistration(
    string Name,
    string CronExpression,
    Type JobType,
    Func<IServiceProvider, IKernJob> Factory,
    KernScheduleOptions Options);
