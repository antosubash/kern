using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Kern.AI;

public sealed class KernAIOptions
{
    /// <summary>
    /// When set, registers the multi-node PostgreSQL agent session store; when null, registers the in-memory store for tests and zero-config local dev.
    /// </summary>
    public string? PostgresConnectionString { get; set; }

    /// <summary>
    /// Internal test hook to use the injected <see cref="TimeProvider"/> instead of PostgreSQL <c>now()</c>.
    /// </summary>
    internal bool UseClientClock { get; set; }

    public int MaxApprovalRounds { get; set; } = 8;

    public TimeSpan DefaultApprovalTimeout { get; set; } = TimeSpan.FromHours(24);

    public Func<IServiceProvider, IChatClient>? ChatClientFactory { get; set; }

    public Func<IServiceProvider, IEmbeddingGenerator<string, Embedding<float>>>? EmbeddingGeneratorFactory { get; set; }

    public IList<KernAgentRegistration> Agents { get; } = [];

    public IList<KernMcpServerOptions> McpServers { get; } = [];

    public KernAIOptions RegisterAgent(string name, Func<IServiceProvider, AIAgent> factory)
    {
        Agents.Add(new KernAgentRegistration(name, factory));
        return this;
    }

    public KernAIOptions AddMcpServer(string name, Action<KernMcpServerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);

        KernMcpServerOptions server = new() { Name = name };
        configure(server);
        McpServers.Add(server);
        return this;
    }
}
