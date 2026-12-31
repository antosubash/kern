using System.Diagnostics;
using Kern.Core.Diagnostics;

namespace Kern.Core.Audit;

/// <summary>
/// Default <see cref="IKernAuditLog"/> implementation that validates, hashes, and redacts audit events
/// before delegating to <see cref="IAuditStore"/> and emitting Rule 14-redacted telemetry.
/// </summary>
public sealed class KernAuditLog : IKernAuditLog
{
    private readonly IAuditStore _store;
    private readonly KernAuditOptions _options;
    private readonly TimeProvider _timeProvider;

    public KernAuditLog(
        IAuditStore store,
        KernAuditOptions options,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);

        _store = store;
        _options = options;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<AuditEvent> RecordAsync(AuditEventInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        AuditEventInput effectiveInput = string.IsNullOrWhiteSpace(input.TraceId) && Activity.Current is { } current
            ? input with { TraceId = current.TraceId.ToString() }
            : input;

        AuditEventWrite write = KernAuditRedactor.ValidateAndRedact(effectiveInput, _options);
        string outcomeTag = KernAuditRedactor.ToLowerString(write.Outcome);

        using Activity? activity = KernDiagnostics.AuditSource.StartActivity("kern.audit.record");
        activity?.SetTag("kern.audit.action", write.Action);
        activity?.SetTag("kern.audit.outcome", outcomeTag);

        AuditEvent recorded = await _store.AppendAsync(write, cancellationToken);

        KernDiagnostics.AuditEvents.Add(
            1,
            new KeyValuePair<string, object?>("kern.audit.action", write.Action),
            new KeyValuePair<string, object?>("kern.audit.outcome", outcomeTag));

        return recorded;
    }

    public async Task<IReadOnlyList<AuditEvent>> RecordBatchAsync(
        IReadOnlyList<AuditEventInput> inputs,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        if (inputs.Count == 0)
        {
            return [];
        }

        string? ambientTraceId = Activity.Current?.TraceId.ToString();
        List<AuditEventWrite> writes = new(inputs.Count);
        foreach (AuditEventInput input in inputs)
        {
            ArgumentNullException.ThrowIfNull(input);
            AuditEventInput effectiveInput = string.IsNullOrWhiteSpace(input.TraceId) && ambientTraceId is not null
                ? input with { TraceId = ambientTraceId }
                : input;
            writes.Add(KernAuditRedactor.ValidateAndRedact(effectiveInput, _options));
        }

        using Activity? activity = KernDiagnostics.AuditSource.StartActivity("kern.audit.record_batch");
        activity?.SetTag("kern.audit.batch_size", writes.Count);

        IReadOnlyList<AuditEvent> recorded = await _store.AppendBatchAsync(writes, cancellationToken);

        foreach (AuditEventWrite write in writes)
        {
            KernDiagnostics.AuditEvents.Add(
                1,
                new KeyValuePair<string, object?>("kern.audit.action", write.Action),
                new KeyValuePair<string, object?>("kern.audit.outcome", KernAuditRedactor.ToLowerString(write.Outcome)));
        }

        return recorded;
    }

    public Task<IReadOnlyList<AuditEvent>> QueryAsync(AuditQuery? query = null, CancellationToken cancellationToken = default)
    {
        AuditQuery validated = KernAuditRedactor.ValidateQuery(query);
        return _store.QueryAsync(validated, cancellationToken);
    }

    public Task<long> PruneAsync(TimeSpan? olderThan = null, CancellationToken cancellationToken = default)
    {
        TimeSpan retention = olderThan ?? _options.RetentionPeriod;
        if (retention <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(olderThan), "Retention duration must be greater than zero.");
        }

        DateTimeOffset cutoff = _timeProvider.GetUtcNow() - retention;
        return _store.PruneAsync(cutoff, cancellationToken);
    }

    public Task<AuditStats> GetStatsAsync(CancellationToken cancellationToken = default) =>
        _store.GetStatsAsync(cancellationToken);
}
