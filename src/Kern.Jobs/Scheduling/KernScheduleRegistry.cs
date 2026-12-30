using System.Collections.Frozen;
using Cronos;

namespace Kern.Jobs.Scheduling;

public sealed class KernScheduleRegistry
{
    private readonly FrozenDictionary<string, KernScheduleEntry> _byName;

    public KernScheduleRegistry(KernJobsOptions options, KernJobRegistry jobRegistry)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(jobRegistry);

        Dictionary<string, KernScheduleEntry> byName = new(StringComparer.Ordinal);
        List<KernScheduleEntry> entries = new(options.Schedules.Count);
        List<string> names = new(options.Schedules.Count);
        List<ScheduleDefinition> definitions = new(options.Schedules.Count);

        foreach (KernScheduleRegistration registration in options.Schedules)
        {
            KernJobRegistration jobRegistration = jobRegistry.GetRequired(registration.JobType);
            string queue = registration.Options.Queue ?? jobRegistration.Options.Queue ?? options.DefaultQueue;

            if (!TryParseCron(registration.CronExpression, out CronExpression? expression))
            {
                throw new InvalidOperationException(
                    $"Schedule '{registration.Name}' has an invalid cron expression '{registration.CronExpression}'.");
            }

            if (!TryResolveTimeZone(registration.Options.TimeZone, out TimeZoneInfo? timeZone))
            {
                throw new InvalidOperationException(
                    $"Schedule '{registration.Name}' has an unknown time zone '{registration.Options.TimeZone}'.");
            }

            IScheduleDispatcher dispatcher = CreateDispatcher(registration.JobType, registration.Factory);
            KernScheduleEntry entry = new(
                registration,
                expression!,
                timeZone!,
                jobRegistration.Name,
                queue,
                dispatcher);

            byName.Add(registration.Name, entry);
            entries.Add(entry);
            names.Add(registration.Name);
            definitions.Add(new ScheduleDefinition(
                registration.Name,
                registration.CronExpression,
                registration.Options.TimeZone,
                jobRegistration.Name,
                queue));
        }

        _byName = byName.ToFrozenDictionary(StringComparer.Ordinal);
        Entries = entries;
        Names = names;
        Definitions = definitions;
    }

    internal IReadOnlyList<KernScheduleEntry> Entries { get; }

    public IReadOnlyList<string> Names { get; }

    public IReadOnlyList<ScheduleDefinition> Definitions { get; }

    internal bool TryGet(string name, out KernScheduleEntry? entry)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _byName.TryGetValue(name, out entry);
    }

    public DateTimeOffset? ComputeNextOccurrence(string name, DateTimeOffset fromUtc)
    {
        ArgumentNullException.ThrowIfNull(name);

        if (!_byName.TryGetValue(name, out KernScheduleEntry? entry))
        {
            return null;
        }

        DateTimeOffset? next = entry.Expression.GetNextOccurrence(
            fromUtc.ToUniversalTime(),
            entry.TimeZoneInfo,
            inclusive: false);

        return next?.ToUniversalTime();
    }

    internal static bool TryParseCron(string? expression, out CronExpression? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(expression))
        {
            return false;
        }

        return CronExpression.TryParse(expression, CronFormat.Standard, out parsed);
    }

    internal static bool TryResolveTimeZone(string? timeZoneId, out TimeZoneInfo? timeZone)
    {
        timeZone = null;
        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            return false;
        }

        if (string.Equals(timeZoneId, "UTC", StringComparison.Ordinal))
        {
            timeZone = TimeZoneInfo.Utc;
            return true;
        }

        return TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId, out timeZone);
    }

    private static IScheduleDispatcher CreateDispatcher(Type jobType, Func<IServiceProvider, IKernJob> factory)
    {
        Type dispatcherType = typeof(ScheduleDispatcher<>).MakeGenericType(jobType);
        return (IScheduleDispatcher)Activator.CreateInstance(dispatcherType, factory)!;
    }

    internal interface IScheduleDispatcher
    {
        Task<QueueEnqueueResult> DispatchAsync(
            IKernQueue queue,
            IServiceProvider services,
            KernDispatchOptions dispatchOptions,
            CancellationToken cancellationToken);
    }

    internal sealed record KernScheduleEntry(
        KernScheduleRegistration Registration,
        CronExpression Expression,
        TimeZoneInfo TimeZoneInfo,
        string JobName,
        string Queue,
        IScheduleDispatcher Dispatcher);

    private sealed class ScheduleDispatcher<TJob>(Func<IServiceProvider, IKernJob> factory) : IScheduleDispatcher
        where TJob : IKernJob
    {
        public Task<QueueEnqueueResult> DispatchAsync(
            IKernQueue queue,
            IServiceProvider services,
            KernDispatchOptions dispatchOptions,
            CancellationToken cancellationToken)
        {
            IKernJob rawJob = factory(services);
            if (rawJob is not TJob typedJob)
            {
                throw new InvalidOperationException(
                    $"Schedule factory for '{typeof(TJob).Name}' returned null or an incompatible job instance.");
            }

            return queue.DispatchAsync(typedJob, dispatchOptions, cancellationToken);
        }
    }
}
