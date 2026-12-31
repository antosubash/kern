using Kern.Core.Audit;
using NpgsqlTypes;

namespace Kern.Playground.Data;

[KernAuditable("task")]
public sealed class TaskEntity
{
    public int Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public string Notes { get; set; } = string.Empty;

    [KernAuditedProperty]
    public bool Done { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public string? OwnerId { get; set; }

    public NpgsqlTsVector SearchVector { get; set; } = null!;
}
