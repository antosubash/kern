using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using Kern.Core.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Kern.Data.Audit;

/// <summary>
/// Optional context provider allowing applications to supply the current actor
/// (for example from an authenticated HTTP request or background job) to
/// <see cref="KernAuditSaveChangesInterceptor"/> without coupling <c>Kern.Data</c>
/// to <c>IHttpContextAccessor</c>.
/// </summary>
public interface IAuditActorContextAccessor
{
    (AuditActorType ActorType, string? ActorId) GetCurrentActor();
}

/// <summary>
/// Opt-in EF Core <see cref="SaveChangesInterceptor"/> that records audit events strictly for
/// entities annotated with <see cref="KernAuditableAttribute"/> and only includes properties
/// explicitly annotated with <see cref="KernAuditedPropertyAttribute"/> (Rule 14).
/// </summary>
public sealed class KernAuditSaveChangesInterceptor : SaveChangesInterceptor
{
    private readonly IKernAuditLog _auditLog;
    private readonly IAuditActorContextAccessor? _actorAccessor;
    private readonly ConcurrentDictionary<Type, AuditableTypeInfo?> _typeCache = new();
    private readonly ConcurrentDictionary<DbContext, List<PendingAuditEntry>> _pendingByContext = new();

    public KernAuditSaveChangesInterceptor(
        IKernAuditLog auditLog,
        IAuditActorContextAccessor? actorAccessor = null)
    {
        ArgumentNullException.ThrowIfNull(auditLog);

        _auditLog = auditLog;
        _actorAccessor = actorAccessor;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);

        if (eventData.Context is not null)
        {
            List<PendingAuditEntry> entries = CaptureEntries(eventData.Context);
            if (entries.Count > 0)
            {
                _pendingByContext[eventData.Context] = entries;
            }
            else
            {
                _pendingByContext.TryRemove(eventData.Context, out _);
            }
        }

        return ValueTask.FromResult(result);
    }

    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);

        if (eventData.Context is not null &&
            _pendingByContext.TryRemove(eventData.Context, out List<PendingAuditEntry>? pending))
        {
            (AuditActorType actorType, string? actorId) = _actorAccessor?.GetCurrentActor()
                ?? (AuditActorType.System, null);

            if (pending.Count == 1)
            {
                PendingAuditEntry entry = pending[0];
                await _auditLog.RecordAsync(
                    new AuditEventInput
                    {
                        Action = entry.Action,
                        ActorType = actorType,
                        ActorId = actorId,
                        ResourceType = entry.ResourceType,
                        ResourceId = ResolvePrimaryKey(entry.EntityEntry),
                        Outcome = AuditOutcome.Success,
                        Metadata = entry.Metadata,
                    },
                    cancellationToken);
            }
            else if (pending.Count > 1)
            {
                List<AuditEventInput> batch = new(pending.Count);
                foreach (PendingAuditEntry entry in pending)
                {
                    batch.Add(new AuditEventInput
                    {
                        Action = entry.Action,
                        ActorType = actorType,
                        ActorId = actorId,
                        ResourceType = entry.ResourceType,
                        ResourceId = ResolvePrimaryKey(entry.EntityEntry),
                        Outcome = AuditOutcome.Success,
                        Metadata = entry.Metadata,
                    });
                }

                _ = await _auditLog.RecordBatchAsync(batch, cancellationToken);
            }
        }

        return result;
    }

    public override Task SaveChangesFailedAsync(
        DbContextErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);

        if (eventData.Context is not null)
        {
            _pendingByContext.TryRemove(eventData.Context, out _);
        }

        return Task.CompletedTask;
    }

    private List<PendingAuditEntry> CaptureEntries(DbContext context)
    {
        List<PendingAuditEntry> captured = [];

        foreach (EntityEntry entry in context.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
            {
                continue;
            }

            AuditableTypeInfo? typeInfo = _typeCache.GetOrAdd(entry.Metadata.ClrType, InspectType);
            if (typeInfo is null)
            {
                continue;
            }

            string verb = entry.State switch
            {
                EntityState.Added => "created",
                EntityState.Modified => "updated",
                EntityState.Deleted => "deleted",
                _ => "changed",
            };

            Dictionary<string, string> metadata = [];
            List<string> changedFields = [];

            foreach (AuditedPropertyInfo propInfo in typeInfo.Properties)
            {
                PropertyEntry? propEntry = entry.Properties.FirstOrDefault(
                    p => string.Equals(p.Metadata.Name, propInfo.ClrPropertyName, StringComparison.Ordinal));
                if (propEntry is null)
                {
                    continue;
                }

                if (entry.State == EntityState.Modified && !propEntry.IsModified)
                {
                    continue;
                }

                changedFields.Add(propInfo.AuditFieldName);
                object? rawValue = entry.State == EntityState.Deleted
                    ? propEntry.OriginalValue
                    : propEntry.CurrentValue;

                metadata[propInfo.AuditFieldName] = FormatPropertyValue(rawValue);
            }

            if (entry.State == EntityState.Modified && changedFields.Count == 0)
            {
                continue;
            }

            if (changedFields.Count > 0)
            {
                metadata["changed_fields"] = string.Join(',', changedFields);
            }

            string action = $"{ToLowerAscii(typeInfo.ResourceType)}.{verb}";
            captured.Add(new PendingAuditEntry(entry, typeInfo.ResourceType, action, metadata));
        }

        return captured;
    }

    private static string? ResolvePrimaryKey(EntityEntry entry)
    {
        var primaryKey = entry.Metadata.FindPrimaryKey();
        if (primaryKey is null || primaryKey.Properties.Count == 0)
        {
            return null;
        }

        List<string> parts = new(primaryKey.Properties.Count);
        foreach (var keyProp in primaryKey.Properties)
        {
            object? value = entry.Property(keyProp.Name).CurrentValue ?? entry.Property(keyProp.Name).OriginalValue;
            if (value is null)
            {
                return null;
            }

            parts.Add(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
        }

        return string.Join(':', parts);
    }

    private static string FormatPropertyValue(object? value)
    {
        if (value is null)
        {
            return "null";
        }

        string formatted = value switch
        {
            DateTimeOffset dto => dto.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            DateTime dt => dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            bool b => b ? "true" : "false",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
        };

        return formatted.Length > KernAuditOptions.DefaultMaxMetadataValueLength
            ? formatted[..KernAuditOptions.DefaultMaxMetadataValueLength]
            : formatted;
    }

    private static AuditableTypeInfo? InspectType(Type type)
    {
        KernAuditableAttribute? auditable = type.GetCustomAttribute<KernAuditableAttribute>(inherit: false);
        if (auditable is null)
        {
            return null;
        }

        string resourceType = KernAuditRedactor.ValidateOptionalIdentifier(
            auditable.ResourceType,
            KernAuditRedactor.MaxResourceTypeLength,
            nameof(KernAuditableAttribute.ResourceType))!;

        List<AuditedPropertyInfo> props = [];
        foreach (PropertyInfo prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            KernAuditedPropertyAttribute? propAttr = prop.GetCustomAttribute<KernAuditedPropertyAttribute>(inherit: false);
            if (propAttr is null)
            {
                continue;
            }

            string fieldName = string.IsNullOrWhiteSpace(propAttr.Name)
                ? ToLowerAscii(prop.Name)
                : propAttr.Name;

            props.Add(new AuditedPropertyInfo(prop.Name, fieldName));
        }

        return new AuditableTypeInfo(resourceType, props);
    }

    private static string ToLowerAscii(string value) =>
        string.Create(value.Length, value, static (span, source) =>
        {
            for (int i = 0; i < source.Length; i++)
            {
                char c = source[i];
                span[i] = c is >= 'A' and <= 'Z' ? (char)(c + ('a' - 'A')) : c;
            }
        });

    private sealed record AuditableTypeInfo(string ResourceType, IReadOnlyList<AuditedPropertyInfo> Properties);

    private sealed record AuditedPropertyInfo(string ClrPropertyName, string AuditFieldName);

    private sealed record PendingAuditEntry(
        EntityEntry EntityEntry,
        string ResourceType,
        string Action,
        Dictionary<string, string> Metadata);
}
