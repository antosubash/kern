using Kern.Core.Audit;
using Kern.Data.Conventions;
using NpgsqlTypes;

namespace Kern.Playground.Data;

[KernAuditable("task")]
public sealed class TaskEntity : IConcurrencyEntity
{
    public int Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public string Notes { get; set; } = string.Empty;

    [KernAuditedProperty]
    public bool Done { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public string? OwnerId { get; set; }

    public uint RowVersion { get; set; }

    public NpgsqlTsVector SearchVector { get; set; } = null!;
}
