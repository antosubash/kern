using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace Kern.AI.Tools;

public sealed record KernMcpServerDescriptor(
    string Name,
    string TransportKind,
    bool RequireApproval,
    int? AllowedToolCount);

public sealed class KernMcpToolSession : IAsyncDisposable
{
    public KernMcpToolSession(string serverName, McpClient client, IReadOnlyList<AITool> tools)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverName);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(tools);

        ServerName = serverName;
        Client = client;
        Tools = tools;
    }

    public string ServerName { get; }

    public McpClient Client { get; }

    public IReadOnlyList<AITool> Tools { get; }

    public ValueTask DisposeAsync() => Client.DisposeAsync();
}

public interface IKernMcpToolProvider
{
    IReadOnlyList<KernMcpServerDescriptor> RegisteredServers { get; }

    Task<KernMcpToolSession> ConnectAsync(string serverName, CancellationToken cancellationToken = default);
}
