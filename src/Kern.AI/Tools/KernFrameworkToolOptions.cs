namespace Kern.AI.Tools;

public sealed class KernFrameworkToolOptions
{
    public bool IncludeRouting { get; set; } = true;

    public bool IncludeQueues { get; set; } = true;

    public bool IncludeWorkflows { get; set; } = true;

    public bool IncludeRealtime { get; set; } = true;

    public bool IncludeMutations { get; set; }

    public bool RequireApprovalForMutations { get; set; } = true;
}

public sealed record KernBuiltInToolDescriptor(
    string Name,
    string Subsystem,
    bool IsMutation,
    bool RequiresApprovalByDefault,
    string Description);
