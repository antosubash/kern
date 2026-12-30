namespace Kern.AI;

public interface IAgentSessionStore
{
    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    Task<AgentSessionRecord?> GetAsync(string sessionId, CancellationToken cancellationToken = default);

    Task<AgentSessionSaveResult> SaveAsync(
        string sessionId,
        string agentName,
        string stateJson,
        int expectedVersion,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AgentSessionSummary>> ListAsync(
        string? agentName = null,
        int limit = 25,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(string sessionId, CancellationToken cancellationToken = default);
}
