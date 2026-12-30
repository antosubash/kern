using System.Diagnostics;
using System.Text.Json;
using Kern.Core.Diagnostics;
using Kern.Jobs.Workflows;
using Kern.Realtime;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Kern.AI.Workflows;

public static class WorkflowAgentExtensions
{
    public static async Task<KernAgentRunResult> RunAgentAsync(
        this WorkflowRun run,
        IServiceProvider services,
        string agentName,
        string prompt,
        KernAgentRunOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentName);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);

        IKernAgentRegistry registry = services.GetRequiredService<IKernAgentRegistry>();
        IAgentSessionStore sessionStore = services.GetRequiredService<IAgentSessionStore>();
        KernAIOptions aiOptions = services.GetRequiredService<KernAIOptions>();
        IKernBroadcaster? broadcaster = services.GetService<IKernBroadcaster>();

        string stepPrefix = options?.StepPrefix ?? "agent";
        if (!KernAIValidator.IsValidStepPrefix(stepPrefix))
        {
            throw new ArgumentException(
                $"StepPrefix '{stepPrefix}' must match '^[a-z][a-z0-9:._-]*$'.",
                nameof(options));
        }

        int maxRounds = options?.MaxApprovalRounds ?? aiOptions.MaxApprovalRounds;
        if (maxRounds is < KernAIValidator.MinApprovalRounds or > KernAIValidator.MaxApprovalRounds)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                maxRounds,
                $"MaxApprovalRounds must be between {KernAIValidator.MinApprovalRounds} and {KernAIValidator.MaxApprovalRounds}.");
        }

        TimeSpan approvalTimeout = options?.ApprovalTimeout ?? aiOptions.DefaultApprovalTimeout;
        if (approvalTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                approvalTimeout,
                "ApprovalTimeout must be greater than zero.");
        }

        string sessionId = string.IsNullOrWhiteSpace(options?.SessionId)
            ? run.RunId.ToString("N")
            : options.SessionId;

        List<ChatMessage> nextMessages = [new ChatMessage(ChatRole.User, prompt)];

        for (int round = 0; round <= maxRounds; round++)
        {
            IReadOnlyList<ChatMessage> turnMessages = nextMessages;
            int currentRound = round;

            AgentTurnOutcome outcome = await run.StepAsync(
                $"{stepPrefix}.turn.{currentRound}",
                ct => ExecuteTurnAsync(
                    run.RunId,
                    sessionId,
                    agentName,
                    currentRound,
                    turnMessages,
                    options,
                    services,
                    registry,
                    sessionStore,
                    broadcaster,
                    ct),
                cancellationToken);

            if (outcome.PendingApprovals.Count == 0)
            {
                return new KernAgentRunResult(sessionId, outcome.FinalText, currentRound, outcome.SessionVersion);
            }

            if (currentRound == maxRounds)
            {
                throw new InvalidOperationException(
                    $"Agent '{agentName}' exceeded maximum approval rounds ({maxRounds}).");
            }

            AgentApprovalBatchDecision decision = await run.WaitForAsync<AgentApprovalBatchDecision>(
                $"{stepPrefix}.approval.{currentRound}",
                new WorkflowWaitOptions
                {
                    Timeout = approvalTimeout,
                    OnTokenCreated = async (tokenId, ct) =>
                    {
                        if (!string.IsNullOrEmpty(options?.StreamChannel) && broadcaster is not null)
                        {
                            await broadcaster.BroadcastAsync(
                                options.StreamChannel,
                                "agent.approval_required",
                                new
                                {
                                    runId = run.RunId,
                                    sessionId,
                                    round = currentRound,
                                    tokenId,
                                    requests = outcome.PendingApprovals,
                                },
                                ct);
                        }

                        if (options?.OnApprovalRequired is not null)
                        {
                            await options.OnApprovalRequired(tokenId, outcome.PendingApprovals, ct);
                        }
                    },
                },
                cancellationToken);

            Dictionary<string, ToolApprovalDecision> decisionsById = ValidateDecisions(outcome.PendingApprovals, decision);
            nextMessages = BuildApprovalResponseMessages(outcome.PendingRequestsJson, outcome.PendingApprovals.Count, decisionsById);
        }

        throw new InvalidOperationException($"Agent '{agentName}' exceeded maximum approval rounds ({maxRounds}).");
    }

    private static async Task<AgentTurnOutcome> ExecuteTurnAsync(
        Guid runId,
        string sessionId,
        string agentName,
        int round,
        IReadOnlyList<ChatMessage> messages,
        KernAgentRunOptions? options,
        IServiceProvider services,
        IKernAgentRegistry registry,
        IAgentSessionStore sessionStore,
        IKernBroadcaster? broadcaster,
        CancellationToken cancellationToken)
    {
        TimeProvider timeProvider = services.GetService<TimeProvider>() ?? TimeProvider.System;
        long startTimestamp = timeProvider.GetTimestamp();
        using Activity? activity = KernDiagnostics.AISource.StartActivity("kern.ai.turn");
        activity?.SetTag("kern.ai.agent", agentName);
        activity?.SetTag("kern.ai.round", round);

        int pendingApprovalCount = 0;
        bool recorded = false;
        try
        {
            await sessionStore.EnsureSchemaAsync(cancellationToken);

            AIAgent agent = registry.GetRequiredAgent(agentName, services);
            AgentSessionRecord? existing = await sessionStore.GetAsync(sessionId, cancellationToken);

            AgentSession session;
            int expectedVersion;
            if (existing is not null)
            {
                using JsonDocument document = JsonDocument.Parse(existing.StateJson);
                session = await agent.DeserializeSessionAsync(document.RootElement, cancellationToken: cancellationToken);
                expectedVersion = existing.Version;
            }
            else
            {
                session = await agent.CreateSessionAsync(cancellationToken);
                expectedVersion = 0;
            }

            AgentRunOptions? runOptions = options?.AdditionalTools is { Count: > 0 }
                ? new ChatClientAgentRunOptions(new ChatOptions { Tools = [.. options.AdditionalTools] })
                : null;

            List<AgentResponseUpdate> updates = [];
            await foreach (AgentResponseUpdate update in agent.RunStreamingAsync(messages, session, runOptions, cancellationToken))
            {
                updates.Add(update);

                if (!string.IsNullOrEmpty(update.Text) &&
                    !string.IsNullOrEmpty(options?.StreamChannel) &&
                    broadcaster is not null)
                {
                    await broadcaster.BroadcastAsync(
                        options.StreamChannel,
                        "agent.delta",
                        new
                        {
                            runId,
                            sessionId,
                            round,
                            delta = update.Text,
                        },
                        cancellationToken);
                }
            }

            AgentResponse response = updates.ToAgentResponse();
            List<ToolApprovalRequestContent> approvalRequests = ExtractApprovalRequests(response);
            List<PendingToolApproval> pendingApprovals = BuildPendingApprovals(approvalRequests);
            pendingApprovalCount = pendingApprovals.Count;

            string? pendingRequestsJson = approvalRequests.Count > 0
                ? SerializeApprovalRequests(approvalRequests)
                : null;

            JsonElement serializedSession = await agent.SerializeSessionAsync(session, cancellationToken: cancellationToken);
            AgentSessionSaveResult save = await sessionStore.SaveAsync(
                sessionId,
                agentName,
                serializedSession.GetRawText(),
                expectedVersion,
                cancellationToken);

            if (!save.Saved)
            {
                RecordAITurnTelemetry(activity, agentName, "conflict", pendingApprovalCount, timeProvider, startTimestamp);
                recorded = true;
                throw new InvalidOperationException(
                    $"Optimistic concurrency conflict while saving session '{sessionId}' for agent '{agentName}' " +
                    $"(expected version {expectedVersion}, current version {save.Version}).");
            }

            string outcome = pendingApprovalCount > 0 ? "awaiting_approval" : "completed";
            RecordAITurnTelemetry(activity, agentName, outcome, pendingApprovalCount, timeProvider, startTimestamp);
            recorded = true;
            return new AgentTurnOutcome(response.Text, save.Version, pendingApprovals, pendingRequestsJson);
        }
        catch
        {
            if (!recorded)
            {
                RecordAITurnTelemetry(activity, agentName, "failed", pendingApprovalCount, timeProvider, startTimestamp);
            }

            throw;
        }
    }

    private static void RecordAITurnTelemetry(
        Activity? activity,
        string agentName,
        string outcome,
        int pendingApprovals,
        TimeProvider timeProvider,
        long startTimestamp)
    {
        activity?.SetTag("kern.ai.outcome", outcome);
        activity?.SetTag("kern.ai.pending_approvals", pendingApprovals);
        if (outcome is "conflict" or "failed")
        {
            activity?.SetStatus(ActivityStatusCode.Error);
        }

        TagList tags = new()
        {
            { "kern.ai.agent", agentName },
            { "kern.ai.outcome", outcome },
        };
        KernDiagnostics.AITurns.Add(1, tags);
        KernDiagnostics.AITurnDurationMs.Record(timeProvider.GetElapsedTime(startTimestamp).TotalMilliseconds, tags);
    }

    private static List<ToolApprovalRequestContent> ExtractApprovalRequests(AgentResponse response)
    {
        List<ToolApprovalRequestContent> requests = [];
        HashSet<string> seenIds = new(StringComparer.Ordinal);

        foreach (ChatMessage message in response.Messages)
        {
            foreach (ToolApprovalRequestContent request in message.Contents.OfType<ToolApprovalRequestContent>())
            {
                if (seenIds.Add(request.RequestId))
                {
                    requests.Add(request);
                }
            }
        }

        return requests;
    }

    private static List<PendingToolApproval> BuildPendingApprovals(List<ToolApprovalRequestContent> requests)
    {
        List<PendingToolApproval> pending = new(requests.Count);

        foreach (ToolApprovalRequestContent request in requests)
        {
            string functionName = request.ToolCall is FunctionCallContent fn ? fn.Name : string.Empty;
            string? argumentsJson = request.ToolCall is FunctionCallContent { Arguments: not null } functionCall
                ? JsonSerializer.Serialize(functionCall.Arguments, AIJsonUtilities.DefaultOptions)
                : null;

            pending.Add(new PendingToolApproval(
                request.RequestId,
                request.ToolCall.CallId,
                functionName,
                argumentsJson));
        }

        return pending;
    }

    private static Dictionary<string, ToolApprovalDecision> ValidateDecisions(
        IReadOnlyList<PendingToolApproval> pendingApprovals,
        AgentApprovalBatchDecision? batch)
    {
        if (batch?.Decisions is null || batch.Decisions.Count == 0)
        {
            throw new InvalidOperationException("Tool approval decision payload must contain at least one decision.");
        }

        HashSet<string> expectedIds = new(
            pendingApprovals.Select(static approval => approval.RequestId),
            StringComparer.Ordinal);

        Dictionary<string, ToolApprovalDecision> byId = new(StringComparer.Ordinal);
        foreach (ToolApprovalDecision decision in batch.Decisions)
        {
            if (decision is null || string.IsNullOrWhiteSpace(decision.RequestId))
            {
                throw new InvalidOperationException("Each tool approval decision must specify a non-empty RequestId.");
            }

            if (!expectedIds.Contains(decision.RequestId))
            {
                throw new InvalidOperationException($"Unknown tool approval RequestId '{decision.RequestId}'.");
            }

            if (!byId.TryAdd(decision.RequestId, decision))
            {
                throw new InvalidOperationException($"Duplicate tool approval decision for RequestId '{decision.RequestId}'.");
            }
        }

        foreach (string expectedId in expectedIds)
        {
            if (!byId.ContainsKey(expectedId))
            {
                throw new InvalidOperationException($"Missing tool approval decision for RequestId '{expectedId}'.");
            }
        }

        return byId;
    }

    private static List<ChatMessage> BuildApprovalResponseMessages(
        string? pendingRequestsJson,
        int expectedCount,
        Dictionary<string, ToolApprovalDecision> decisionsById)
    {
        if (string.IsNullOrWhiteSpace(pendingRequestsJson))
        {
            throw new InvalidOperationException("Serialized pending tool approval requests are missing.");
        }

        List<ToolApprovalRequestContent> requests = DeserializeApprovalRequests(pendingRequestsJson);

        if (requests.Count != expectedCount)
        {
            throw new InvalidOperationException(
                "Serialized pending tool approval requests did not match expected approval count.");
        }

        List<AIContent> responseContents = new(requests.Count);
        foreach (ToolApprovalRequestContent request in requests)
        {
            ToolApprovalDecision decision = decisionsById[request.RequestId];
            responseContents.Add(request.CreateResponse(decision.Approved, decision.Reason));
        }

        return [new ChatMessage(ChatRole.User, responseContents)];
    }

    private static string SerializeApprovalRequests(List<ToolApprovalRequestContent> requests)
    {
        List<string> serializedItems = new(requests.Count);
        foreach (ToolApprovalRequestContent request in requests)
        {
            serializedItems.Add(JsonSerializer.Serialize(request, AIJsonUtilities.DefaultOptions));
        }

        return JsonSerializer.Serialize(serializedItems, KernAIValidator.SerializerOptions);
    }

    private static List<ToolApprovalRequestContent> DeserializeApprovalRequests(string pendingRequestsJson)
    {
        List<string>? serializedItems = JsonSerializer.Deserialize<List<string>>(
            pendingRequestsJson,
            KernAIValidator.SerializerOptions);

        if (serializedItems is null)
        {
            throw new InvalidOperationException("Serialized pending tool approval requests could not be deserialized.");
        }

        List<ToolApprovalRequestContent> requests = new(serializedItems.Count);
        foreach (string itemJson in serializedItems)
        {
            ToolApprovalRequestContent? request = JsonSerializer.Deserialize<ToolApprovalRequestContent>(
                itemJson,
                AIJsonUtilities.DefaultOptions);

            if (request is null)
            {
                throw new InvalidOperationException("Serialized pending tool approval request entry was null.");
            }

            requests.Add(request);
        }

        return requests;
    }

    private sealed record AgentTurnOutcome(
        string FinalText,
        int SessionVersion,
        List<PendingToolApproval> PendingApprovals,
        string? PendingRequestsJson);
}
