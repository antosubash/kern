using System.Data.Common;
using System.Text.Json;
using Kern.Data.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Kern.Jobs.Outbox;

public static class KernOutboxJobExtensions
{
    public static Task<OutboxEnqueueResult> EnqueueJobAsync<TJob>(
        this IKernOutbox outbox,
        TJob job,
        KernJobRegistry registry,
        KernJobsOptions jobsOptions,
        DbTransaction? transaction = null,
        KernDispatchOptions? dispatchOptions = null,
        string? dedupKey = null,
        CancellationToken cancellationToken = default)
        where TJob : IKernJob
    {
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(jobsOptions);

        KernJobRegistration registration = registry.GetRequired(typeof(TJob));
        string queue = dispatchOptions?.Queue ?? registration.Options.Queue ?? jobsOptions.DefaultQueue;
        if (!KernJobsValidator.IsValidQueueName(queue))
        {
            throw new ArgumentException(
                $"Queue name '{queue}' must match '^[a-z][a-z0-9:._-]*$'.",
                nameof(dispatchOptions));
        }

        TimeSpan delay = dispatchOptions?.Delay ?? TimeSpan.Zero;
        if (delay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(dispatchOptions), "Dispatch delay must not be negative.");
        }

        if (dispatchOptions?.DeduplicationKey is not null && string.IsNullOrWhiteSpace(dispatchOptions.DeduplicationKey))
        {
            throw new ArgumentException(
                "DeduplicationKey must not be empty or whitespace when specified.",
                nameof(dispatchOptions));
        }

        string jobPayloadJson = JsonSerializer.Serialize(job, KernJobRegistry.SerializerOptions);
        JobOutboxPayload envelope = new(
            queue,
            registration.Name,
            jobPayloadJson,
            registration.Options.MaxAttempts,
            delay,
            dispatchOptions?.DeduplicationKey);

        string envelopeJson = JsonSerializer.Serialize(envelope, JobOutboxHandler.SerializerOptions);
        return outbox.EnqueueAsync(
            JobOutboxHandler.OutboxKind,
            envelopeJson,
            transaction,
            dedupKey,
            cancellationToken: cancellationToken);
    }

    public static Task<OutboxEnqueueResult> EnqueueJobAsync<TJob>(
        this IKernOutbox outbox,
        TJob job,
        KernJobRegistry registry,
        KernJobsOptions jobsOptions,
        DbContext dbContext,
        KernDispatchOptions? dispatchOptions = null,
        string? dedupKey = null,
        CancellationToken cancellationToken = default)
        where TJob : IKernJob
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        DbTransaction? transaction = dbContext.Database.CurrentTransaction?.GetDbTransaction();
        return outbox.EnqueueJobAsync(job, registry, jobsOptions, transaction, dispatchOptions, dedupKey, cancellationToken);
    }
}
