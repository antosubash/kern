namespace Kern.Core.Audit;

/// <summary>
/// Categorizes the principal that initiated an audited operation.
/// </summary>
public enum AuditActorType
{
    User = 0,
    ApiToken = 1,
    System = 2,
    Job = 3,
    Anonymous = 4,
}

/// <summary>
/// Outcome of an audited operation.
/// </summary>
public enum AuditOutcome
{
    Success = 0,
    Denied = 1,
    Failure = 2,
}

/// <summary>
/// Caller-supplied audit event payload passed to <see cref="IKernAuditLog.RecordAsync"/>.
/// Raw identifiers (<see cref="ActorId"/>, <see cref="ResourceId"/>) are SHA-256 hashed before
/// persistence and never stored or logged in plaintext (Rule 14).
/// </summary>
public sealed record AuditEventInput
{
    public required string Action { get; init; }

    public AuditActorType ActorType { get; init; } = AuditActorType.System;

    public string? ActorId { get; init; }

    public string? ResourceType { get; init; }

    public string? ResourceId { get; init; }

    public string? ResourceKey { get; init; }

    public AuditOutcome Outcome { get; init; } = AuditOutcome.Success;

    public string? TraceId { get; init; }

    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>
/// Validated, hashed, and Rule 14-redacted audit record passed to <see cref="IAuditStore.AppendAsync"/>.
/// </summary>
public sealed record AuditEventWrite(
    string Action,
    AuditActorType ActorType,
    string? ActorIdHash,
    string? ResourceType,
    string? ResourceIdHash,
    string? ResourceKey,
    AuditOutcome Outcome,
    string? TraceId,
    IReadOnlyDictionary<string, string> Metadata);

/// <summary>
/// Immutable persisted audit event returned by <see cref="IKernAuditLog"/> and <see cref="IAuditStore"/>.
/// </summary>
public sealed record AuditEvent(
    long Id,
    DateTimeOffset OccurredAt,
    string Action,
    AuditActorType ActorType,
    string? ActorIdHash,
    string? ResourceType,
    string? ResourceIdHash,
    string? ResourceKey,
    AuditOutcome Outcome,
    string? TraceId,
    IReadOnlyDictionary<string, string> Metadata);

/// <summary>
/// Filter parameters for querying persisted audit events.
/// </summary>
public sealed record AuditQuery
{
    public string? Action { get; init; }

    public AuditActorType? ActorType { get; init; }

    public string? ActorIdHash { get; init; }

    public string? ResourceType { get; init; }

    public AuditOutcome? Outcome { get; init; }

    public DateTimeOffset? From { get; init; }

    public DateTimeOffset? To { get; init; }

    public int Limit { get; init; } = KernAuditRedactor.DefaultQueryLimit;
}

/// <summary>
/// Redacted aggregate counts for operational dashboards and CLI summaries.
/// </summary>
public sealed record AuditStats(
    string DriverName,
    long TotalCount,
    long Last24HoursCount,
    long DeniedLast24HoursCount,
    long FailureLast24HoursCount);

/// <summary>
/// Marks an EF Core entity as eligible for opt-in <c>KernAuditSaveChangesInterceptor</c> recording.
/// Only properties explicitly annotated with <see cref="KernAuditedPropertyAttribute"/> are included
/// in audit metadata (Rule 14).
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class KernAuditableAttribute : Attribute
{
    public KernAuditableAttribute(string resourceType)
    {
        ResourceType = resourceType;
    }

    public string ResourceType { get; }
}

/// <summary>
/// Marks an individual non-secret property on a <see cref="KernAuditableAttribute"/> entity
/// to be recorded in allowlisted EF Core audit metadata.
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class KernAuditedPropertyAttribute : Attribute
{
    public KernAuditedPropertyAttribute(string? name = null)
    {
        Name = name;
    }

    public string? Name { get; }
}
