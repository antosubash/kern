using ModelContextProtocol.Client;

namespace Kern.AI;

public sealed class KernMcpServerOptions
{
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Streamable HTTP MCP server endpoint (multi-node safe default).
    /// </summary>
    public Uri? Endpoint { get; set; }

    /// <summary>
    /// Executable command for stdio-based local MCP servers.
    /// </summary>
    public string? Command { get; set; }

    public IList<string> Arguments { get; } = [];

    /// <summary>
    /// Optional custom transport factory (for example, an in-process <c>StreamClientTransport</c> in tests).
    /// </summary>
    public Func<IServiceProvider, IClientTransport>? TransportFactory { get; set; }

    /// <summary>
    /// Additional HTTP headers sent with Streamable HTTP MCP requests. Values are treated as secrets and never logged or displayed.
    /// </summary>
    public IDictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Safe default: wrap discovered remote MCP tools in <c>ApprovalRequiredAIFunction</c> unless listed in <see cref="AutoApprovedTools"/>.
    /// </summary>
    public bool RequireApproval { get; set; } = true;

    /// <summary>
    /// Optional fail-closed allowlist of remote tool names exposed to agents.
    /// </summary>
    public ISet<string>? AllowedTools { get; private set; }

    public KernMcpServerOptions AllowTools(params string[] toolNames)
    {
        ArgumentNullException.ThrowIfNull(toolNames);
        AllowedTools = new HashSet<string>(toolNames, StringComparer.Ordinal);
        return this;
    }

    public KernMcpServerOptions AllowTools(IEnumerable<string> toolNames)
    {
        ArgumentNullException.ThrowIfNull(toolNames);
        AllowedTools = new HashSet<string>(toolNames, StringComparer.Ordinal);
        return this;
    }

    /// <summary>
    /// Tool names exempted from <c>ApprovalRequiredAIFunction</c> wrapping when <see cref="RequireApproval"/> is <see langword="true"/>.
    /// </summary>
    public ISet<string> AutoApprovedTools { get; } = new HashSet<string>(StringComparer.Ordinal);
}
