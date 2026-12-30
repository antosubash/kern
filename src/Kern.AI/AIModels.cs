using System.Text.Json.Serialization;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Kern.AI;

public sealed record KernAgentRegistration(
    string Name,
    Func<IServiceProvider, AIAgent> Factory);

public sealed record AgentSessionRecord(
    string SessionId,
    string AgentName,
    string StateJson,
    int Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record AgentSessionSummary(
    string SessionId,
    string AgentName,
    int Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record AgentSessionSaveResult(
    bool Saved,
    int Version,
    bool Conflict);

public sealed record PendingToolApproval(
    string RequestId,
    string CallId,
    string FunctionName,
    string? ArgumentsJson);

public sealed record ToolApprovalDecision(
    string RequestId,
    bool Approved,
    string? Reason = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AgentApprovalBatchDecision(
    IReadOnlyList<ToolApprovalDecision> Decisions);

public sealed class KernAgentRunOptions
{
    public string? SessionId { get; init; }

    public string StepPrefix { get; init; } = "agent";

    public string? StreamChannel { get; init; }

    public TimeSpan? ApprovalTimeout { get; init; }

    public int? MaxApprovalRounds { get; init; }

    public IList<AITool>? AdditionalTools { get; init; }

    public Func<string, IReadOnlyList<PendingToolApproval>, CancellationToken, Task>? OnApprovalRequired { get; init; }
}

public sealed record KernAgentRunResult(
    string SessionId,
    string FinalText,
    int ApprovalRoundsUsed,
    int SessionVersion);
