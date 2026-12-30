using System.Data.Common;
using System.Text.Json;
using Kern.Data.Outbox;
using Kern.Jobs;
using Kern.Mail.Rendering;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Kern.Mail.Outbox;

public static class KernOutboxMailExtensions
{
    public static Task<OutboxEnqueueResult> SendMailAsync(
        this IKernOutbox outbox,
        KernMailMessage message,
        KernMailOptions mailOptions,
        DbTransaction? transaction = null,
        KernDispatchOptions? dispatchOptions = null,
        string? dedupKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(mailOptions);

        KernMailMessage normalized = KernMailValidator.ValidateAndNormalizeMessage(message, mailOptions);
        if (dispatchOptions?.Delay is { } delay && delay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(dispatchOptions), "Dispatch delay must not be negative.");
        }

        if (dispatchOptions?.DeduplicationKey is not null && string.IsNullOrWhiteSpace(dispatchOptions.DeduplicationKey))
        {
            throw new ArgumentException(
                "DeduplicationKey must not be empty or whitespace when specified.",
                nameof(dispatchOptions));
        }

        MailOutboxPayload envelope = new(
            normalized,
            string.IsNullOrWhiteSpace(dispatchOptions?.Queue) ? mailOptions.QueueName : dispatchOptions.Queue,
            dispatchOptions?.Delay,
            dispatchOptions?.DeduplicationKey);

        string envelopeJson = JsonSerializer.Serialize(envelope, MailOutboxHandler.SerializerOptions);
        return outbox.EnqueueAsync(
            MailOutboxHandler.OutboxKind,
            envelopeJson,
            transaction,
            dedupKey,
            cancellationToken: cancellationToken);
    }

    public static Task<OutboxEnqueueResult> SendMailAsync(
        this IKernOutbox outbox,
        KernMailMessage message,
        KernMailOptions mailOptions,
        DbContext dbContext,
        KernDispatchOptions? dispatchOptions = null,
        string? dedupKey = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        DbTransaction? transaction = dbContext.Database.CurrentTransaction?.GetDbTransaction();
        return outbox.SendMailAsync(message, mailOptions, transaction, dispatchOptions, dedupKey, cancellationToken);
    }

    public static async Task<OutboxEnqueueResult> SendMailTemplateAsync<TComponent>(
        this IKernOutbox outbox,
        KernMailTemplateMessage message,
        IKernMailTemplateRenderer templateRenderer,
        KernMailOptions mailOptions,
        IReadOnlyDictionary<string, object?>? parameters = null,
        DbTransaction? transaction = null,
        KernDispatchOptions? dispatchOptions = null,
        string? dedupKey = null,
        CancellationToken cancellationToken = default)
        where TComponent : IComponent
    {
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(templateRenderer);
        ArgumentNullException.ThrowIfNull(mailOptions);

        KernMailMessage rendered = await KernMailer.BuildTemplateMessageAsync<TComponent>(
            templateRenderer,
            message,
            parameters,
            cancellationToken);

        return await outbox.SendMailAsync(
            rendered,
            mailOptions,
            transaction,
            dispatchOptions,
            dedupKey,
            cancellationToken);
    }

    public static Task<OutboxEnqueueResult> SendMailTemplateAsync<TComponent>(
        this IKernOutbox outbox,
        KernMailTemplateMessage message,
        IKernMailTemplateRenderer templateRenderer,
        KernMailOptions mailOptions,
        DbContext dbContext,
        IReadOnlyDictionary<string, object?>? parameters = null,
        KernDispatchOptions? dispatchOptions = null,
        string? dedupKey = null,
        CancellationToken cancellationToken = default)
        where TComponent : IComponent
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        DbTransaction? transaction = dbContext.Database.CurrentTransaction?.GetDbTransaction();
        return outbox.SendMailTemplateAsync<TComponent>(
            message,
            templateRenderer,
            mailOptions,
            parameters,
            transaction,
            dispatchOptions,
            dedupKey,
            cancellationToken);
    }
}
