using System.Collections.Frozen;
using Microsoft.Agents.AI;

namespace Kern.AI;

public sealed class KernAgentRegistry : IKernAgentRegistry
{
    private readonly FrozenDictionary<string, KernAgentRegistration> _registrations;

    public KernAgentRegistry(KernAIOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        Dictionary<string, KernAgentRegistration> registrations = new(StringComparer.Ordinal);
        foreach (KernAgentRegistration registration in options.Agents)
        {
            registrations.Add(registration.Name, registration);
        }

        _registrations = registrations.ToFrozenDictionary(StringComparer.Ordinal);
        RegisteredAgents = [.. _registrations.Keys.Order(StringComparer.Ordinal)];
    }

    public IReadOnlyList<string> RegisteredAgents { get; }

    public AIAgent GetRequiredAgent(string name, IServiceProvider services)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(services);

        if (!_registrations.TryGetValue(name, out KernAgentRegistration? registration))
        {
            throw new InvalidOperationException($"AI agent '{name}' is not registered in KernAIOptions.");
        }

        AIAgent agent = registration.Factory(services);
        return agent ?? throw new InvalidOperationException($"Factory for AI agent '{name}' returned null.");
    }
}
