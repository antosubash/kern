using Kern.Core;
using Kern.Core.Events;
using Kern.Data.Events;
using Kern.Data.Outbox;
using Kern.Jobs.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.Jobs.Events;

internal sealed record KernQueuedEventMetadata(
    Type JobType,
    Func<object, bool>? ShouldQueue,
    Action<KernDispatchOptions>? ConfigureDispatch,
    Func<IKernOutbox, KernJobRegistry, KernJobsOptions, DbContext, object, KernDispatchOptions?, string?, CancellationToken, Task<OutboxEnqueueResult>> StageOutboxAsync);

/// <summary>
/// Extension methods for registering queued domain event listeners backed by <see cref="IKernQueue"/>
/// and <see cref="IKernOutbox"/>.
/// </summary>
public static class KernJobsEventsExtensions
{
    /// <summary>
    /// Registers a queued listener that maps <typeparamref name="TEvent"/> into <typeparamref name="TJob"/>
    /// and dispatches it to <see cref="IKernQueue"/> (or stages it into <see cref="IKernOutbox"/> during transactional dispatch).
    /// </summary>
    public static KernEventsOptions ListenQueued<TEvent, TJob>(
        this KernEventsOptions options,
        Func<TEvent, TJob> map,
        Action<KernDispatchOptions>? configure = null,
        Func<TEvent, bool>? shouldQueue = null,
        string? name = null)
        where TEvent : IKernEvent
        where TJob : IKernJob
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(map);

        KernDispatchOptions? previewOptions = null;
        if (configure is not null)
        {
            previewOptions = new KernDispatchOptions();
            configure(previewOptions);
        }

        string listenerName = string.IsNullOrWhiteSpace(name)
            ? KernEventsOptions.FormatTypeName(typeof(TJob))
            : name.Trim();

        KernQueuedEventMetadata metadata = new(
            JobType: typeof(TJob),
            ShouldQueue: shouldQueue is null ? null : raw => shouldQueue((TEvent)raw),
            ConfigureDispatch: configure,
            StageOutboxAsync: (outbox, registry, jobsOptions, dbContext, rawEvent, dispatchOptions, dedupKey, ct) =>
            {
                TJob job = map((TEvent)rawEvent);
                return outbox.EnqueueJobAsync(job, registry, jobsOptions, dbContext, dispatchOptions, dedupKey, ct);
            });

        options.AddDescriptor(new KernEventListenerDescriptor(
            eventType: typeof(TEvent),
            eventName: KernEventsOptions.FormatTypeName(typeof(TEvent)),
            listenerType: typeof(TJob),
            listenerName: listenerName,
            mode: KernEventListenerMode.Queued,
            source: KernEventListenerSource.Application,
            executeAsync: async (services, rawEvent, cancellationToken) =>
            {
                TEvent typedEvent = (TEvent)rawEvent;
                if (shouldQueue is not null && !shouldQueue(typedEvent))
                {
                    return;
                }

                IKernQueue queue = services.GetRequiredService<IKernQueue>();
                TJob job = map(typedEvent);
                KernDispatchOptions? dispatchOptions = null;
                if (configure is not null)
                {
                    dispatchOptions = new KernDispatchOptions();
                    configure(dispatchOptions);
                }

                _ = await queue.DispatchAsync(job, dispatchOptions, cancellationToken);
            },
            queueName: previewOptions?.Queue,
            extensionMetadata: metadata));

        return options;
    }

    /// <summary>
    /// Registers both the background job (<typeparamref name="TJob"/> / <typeparamref name="THandler"/>)
    /// and a queued domain event listener for <typeparamref name="TEvent"/> in one call.
    /// </summary>
    public static KernPackageRegistrar ListenQueued<TEvent, TJob, THandler>(
        this KernPackageRegistrar registrar,
        Func<TEvent, TJob> map,
        string? jobName = null,
        Action<KernJobOptions>? configureJob = null,
        Action<KernDispatchOptions>? configureDispatch = null,
        Func<TEvent, bool>? shouldQueue = null,
        string? name = null)
        where TEvent : IKernEvent
        where TJob : IKernJob
        where THandler : class, IKernJobHandler<TJob>
    {
        ArgumentNullException.ThrowIfNull(registrar);
        ArgumentNullException.ThrowIfNull(map);

        registrar.Jobs(jobs => jobs.RegisterJob<TJob, THandler>(name: jobName, configure: configureJob));
        registrar.Events(events => events.ListenQueued(map, configureDispatch, shouldQueue, name));
        return registrar;
    }
}

/// <summary>
/// Stages queued domain event listeners into <see cref="IKernOutbox"/> inside the caller's active EF Core transaction.
/// </summary>
public sealed class KernQueuedEventOutboxStager : IKernQueuedEventOutboxStager
{
    private readonly IKernOutbox? _outbox;
    private readonly KernJobRegistry _jobRegistry;
    private readonly KernJobsOptions _jobsOptions;

    public KernQueuedEventOutboxStager(
        KernJobRegistry jobRegistry,
        KernJobsOptions jobsOptions,
        IKernOutbox? outbox = null)
    {
        ArgumentNullException.ThrowIfNull(jobRegistry);
        ArgumentNullException.ThrowIfNull(jobsOptions);

        _jobRegistry = jobRegistry;
        _jobsOptions = jobsOptions;
        _outbox = outbox;
    }

    public async Task StageAsync(
        KernEventListenerDescriptor descriptor,
        object @event,
        DbContext dbContext,
        string? dedupKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(@event);
        ArgumentNullException.ThrowIfNull(dbContext);

        if (_outbox is null)
        {
            throw new InvalidOperationException(
                "IKernOutbox is not registered. Install KernOutboxPackage to stage queued event listeners in transactions.");
        }

        if (descriptor.ExtensionMetadata is not KernQueuedEventMetadata metadata)
        {
            throw new InvalidOperationException(
                $"Queued event listener '{descriptor.ListenerName}' is missing queued job metadata.");
        }

        if (metadata.ShouldQueue is not null && !metadata.ShouldQueue(@event))
        {
            return;
        }

        KernDispatchOptions? dispatchOptions = null;
        if (metadata.ConfigureDispatch is not null)
        {
            dispatchOptions = new KernDispatchOptions();
            metadata.ConfigureDispatch(dispatchOptions);
        }

        _ = await metadata.StageOutboxAsync(
            _outbox,
            _jobRegistry,
            _jobsOptions,
            dbContext,
            @event,
            dispatchOptions,
            dedupKey,
            cancellationToken);
    }
}
