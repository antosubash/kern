using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace Kern.Data.Outbox;

/// <summary>
/// Application-facing transactional outbox enqueue surface that enlists inserts into the caller's active transaction.
/// </summary>
public interface IKernOutbox
{
    Task<OutboxEnqueueResult> EnqueueAsync(
        string kind,
        string payloadJson,
        DbTransaction? transaction = null,
        string? dedupKey = null,
        int? maxAttempts = null,
        TimeSpan? delay = null,
        CancellationToken cancellationToken = default);

    Task<OutboxEnqueueResult> EnqueueAsync(
        string kind,
        string payloadJson,
        DbContext dbContext,
        string? dedupKey = null,
        int? maxAttempts = null,
        TimeSpan? delay = null,
        CancellationToken cancellationToken = default);
}
