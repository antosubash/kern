using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Kern.Data.Outbox;

public sealed class KernOutbox : IKernOutbox
{
    private readonly IOutboxStore _store;
    private readonly KernOutboxOptions _options;

    public KernOutbox(IOutboxStore store, KernOutboxOptions options)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);

        _store = store;
        _options = options;
    }

    public async Task<OutboxEnqueueResult> EnqueueAsync(
        string kind,
        string payloadJson,
        DbTransaction? transaction = null,
        string? dedupKey = null,
        int? maxAttempts = null,
        TimeSpan? delay = null,
        CancellationToken cancellationToken = default)
    {
        OutboxEnqueueRequest request = new(
            kind,
            payloadJson,
            dedupKey,
            maxAttempts ?? _options.MaxAttempts,
            delay);

        KernOutboxValidator.ValidateEnqueueRequest(request, _options);
        return await _store.InsertAsync(request, transaction, cancellationToken);
    }

    public Task<OutboxEnqueueResult> EnqueueAsync(
        string kind,
        string payloadJson,
        DbContext dbContext,
        string? dedupKey = null,
        int? maxAttempts = null,
        TimeSpan? delay = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dbContext);

        DbTransaction? transaction = dbContext.Database.CurrentTransaction?.GetDbTransaction();
        return EnqueueAsync(kind, payloadJson, transaction, dedupKey, maxAttempts, delay, cancellationToken);
    }
}
