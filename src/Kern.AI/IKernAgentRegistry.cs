using Microsoft.Agents.AI;

namespace Kern.AI;

public interface IKernAgentRegistry
{
    IReadOnlyList<string> RegisteredAgents { get; }

    AIAgent GetRequiredAgent(string name, IServiceProvider services);
}
